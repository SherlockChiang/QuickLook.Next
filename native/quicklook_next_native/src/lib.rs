//! QuickLook Next — native spike (Rust cdylib).
//!
//! Validates the three native unknowns:
//!   1. C ABI export + Rust→C# function-pointer callback (string intents).
//!   2. WH_KEYBOARD_LL hook on a dedicated pumped thread; the hook proc stays cheap and posts a
//!      thread message, so the (latency-critical) COM selection read happens off the hook callback.
//!   3. Explorer current selection via COM (IShellWindows → IShellBrowser → IFolderView), and that
//!      of a file dialog via UI Automation.

#![deny(unsafe_op_in_unsafe_fn)]
#![deny(clippy::undocumented_unsafe_blocks)]

use std::fs;
use std::io::{self, BufReader, Read, Seek, SeekFrom};
use std::mem::size_of;
use std::path::Path;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, AtomicUsize, Ordering};
use std::sync::mpsc;
use std::sync::{Arc, Mutex, OnceLock};
use std::time::{Duration, Instant};

use image::{AnimationDecoder, ImageDecoder, ImageFormat, ImageReader};

mod archive_time;
mod ffi;
mod native_input;
mod preview;
mod rar_listing;
mod win32;

include!("abi_generated.rs");
mod abi_signatures_generated;

// Keep moved archive-entry exports available to crate-local integration tests and adapters.
#[allow(unused_imports)]
pub(crate) use ffi::archive_entry::{
    ql_extract_archive_entry, ql_extract_archive_entry_cancelable, ql_extract_archive_entry_handle,
    ql_extract_archive_entry_to_output_handle,
};
// Keep shared FFI helpers available to the remaining crate-local adapters.
pub(crate) use ffi::common::{ffi_boundary, ffi_void_boundary, utf8_arg};
// Keep stable ABI discovery available to crate-local tests and adapters.
#[allow(unused_imports)]
pub(crate) use ffi::contract::{ql_abi_version, ql_capabilities, ql_probe};
// Keep moved database preview exports available to crate-local tests and adapters.
#[allow(unused_imports)]
pub(crate) use ffi::database::{ql_preview_database_cancelable, ql_preview_sqlite_handles};
// Keep the moved path probe export available to crate-local tests and adapters.
#[allow(unused_imports)]
pub(crate) use ffi::file_probe::ql_probe_file;
// Keep moved container HANDLE preview exports available to crate-local tests.
#[allow(unused_imports)]
pub(crate) use ffi::handle_container::{
    ql_preview_archive_handle, ql_preview_ebook_handle, ql_preview_office_handle,
    ql_preview_office_pages_handle, ql_preview_package_handle,
};
// Keep moved Office/package Hero exports available to crate-local tests and adapters.
#[allow(unused_imports)]
pub(crate) use ffi::hero_image::{
    ql_extract_office_image, ql_extract_office_image_cancelable, ql_extract_office_image_handle,
    ql_extract_office_layout_image_handle, ql_extract_package_icon,
    ql_extract_package_icon_cancelable, ql_extract_package_icon_handle,
};
// Keep shared HANDLE boundary helpers and moved foundational adapters available to the root.
#[allow(unused_imports)]
pub(crate) use ffi::handle_preview::{
    preview_handle_v2, ql_extract_pdf_text_handle, ql_preview_image_metadata_handle,
    ql_probe_file_handle, reader_preview_status, reopen_handle_input_v2,
};
// Keep moved structured HANDLE preview exports available to crate-local tests.
#[allow(unused_imports)]
pub(crate) use ffi::handle_structured::{
    ql_preview_executable_handle, ql_preview_mail_handle, ql_preview_text_handle,
    ql_preview_torrent_handle,
};
// Keep the lifetime of Office page previews available to crate-local tests.
#[allow(unused_imports)]
pub(crate) use ffi::office_pages::{ql_close_office_pages, ql_open_office_pages};
// Keep the moved path-preview symbols available to crate-local tests and adapters.
#[allow(unused_imports)]
pub(crate) use ffi::path_preview::{
    ql_preview_archive, ql_preview_ebook, ql_preview_ebook_cancelable, ql_preview_executable,
    ql_preview_executable_cancelable, ql_preview_image_metadata, ql_preview_info,
    ql_preview_office, ql_preview_text, ql_preview_text_cancelable, ql_preview_torrent,
    ql_preview_torrent_cancelable,
};
// Keep open PDF documents available to crate-local tests.
#[allow(unused_imports)]
pub(crate) use ffi::pdf_document::{
    ql_close_pdf_document, ql_open_pdf_document_handle, ql_pdf_document_info, ql_pdf_document_pages,
};
// Keep the moved route symbols available to crate-local integration tests and adapters.
#[allow(unused_imports)]
pub(crate) use ffi::routing::{ql_is_archive, ql_is_text, ql_preview_folder};
// Keep moved static-image exports available to crate-local tests and adapters.
#[allow(unused_imports)]
pub(crate) use ffi::static_image::{
    ql_decode_image, ql_decode_image_cancelable, ql_decode_image_handle,
    ql_decode_image_sized_cancelable, ql_decode_image_with_waveform_handle,
};

use windows::core::*;
use windows::Win32::Foundation::*;
use windows::Win32::System::Com::*;
use windows::Win32::System::Threading::GetCurrentThreadId;
use windows::Win32::System::Variant::*;
use windows::Win32::UI::Input::KeyboardAndMouse::GetAsyncKeyState;
use windows::Win32::UI::Shell::*;
use windows::Win32::UI::WindowsAndMessaging::*;

use win32::file_dialog::FileDialog;

const VK_SPACE_U32: u32 = 0x20;
const VK_ESCAPE_U32: u32 = 0x1B;
const VK_SHIFT_U32: u32 = 0x10;
const VK_CONTROL_U32: u32 = 0x11;
const VK_MENU_U32: u32 = 0x12;
const VK_LEFT_U32: u32 = 0x25;
const VK_UP_U32: u32 = 0x26;
const VK_RIGHT_U32: u32 = 0x27;
const VK_DOWN_U32: u32 = 0x28;
const VK_OEM_PLUS_U32: u32 = 0xBB; // '=' / '+'
const VK_OEM_MINUS_U32: u32 = 0xBD; // '-' / '_'
const VK_ADD_U32: u32 = 0x6B; // numpad +
const VK_SUBTRACT_U32: u32 = 0x6D; // numpad -
const VK_F5_U32: u32 = 0x74;
const VK_F11_U32: u32 = 0x7A;

type Callback = unsafe extern "C" fn(*const u16);
pub type CancelCallback = extern "C" fn() -> bool;
pub type AnimationOutputCallback = extern "C" fn(usize) -> *mut u8;
type AnimationFrameBgra = (u32, Vec<u8>);
type DecodedAnimationBgra = (u32, u32, Vec<AnimationFrameBgra>, bool);

// The packet header predates explicit truncation metadata. Keep the 12-byte ABI stable and use
// the otherwise-unused high bit of the frame-count field as a sideband flag. Consumers mask the
// bit before validating the count; packets emitted by older hosts (which never set it) remain
// valid and are interpreted as complete.
const ANIMATION_PACKET_TRUNCATED_FLAG: u32 = 0x8000_0000;
const ANIMATION_PACKET_FRAME_COUNT_MASK: u32 = !ANIMATION_PACKET_TRUNCATED_FLAG;

enum SelectionRequest {
    Read {
        tag: &'static str,
        cancel_generation: u64,
    },
    ApplySelection,
    Neighbor(NeighborRequest),
    Stop,
}

struct SelectionUpdate {
    frame: isize,
    view: isize,
    preview: isize,
    cancel_generation: u64,
    path: String,
}

struct NeighborRequest {
    frame: isize,
    view: isize,
    preview: isize,
    cancel_generation: u64,
    path: String,
    step: i32,
    extensions: Vec<String>,
    deadline: Instant,
    reply: mpsc::SyncSender<ShellNeighbor>,
}

#[derive(Debug, PartialEq, Eq)]
enum ShellNeighbor {
    /// One file, or in a file dialog all files that the item may be, and the first of them to show.
    Found(ShellSelection),
    /// The view order was resolved and holds no other matching item.
    None,
    /// The Shell view could not answer; the caller uses its own ordering.
    Unavailable,
}

struct SelectionWorker {
    sender: mpsc::SyncSender<SelectionRequest>,
    pending_selection: Arc<Mutex<Option<SelectionUpdate>>>,
    thread: std::thread::JoinHandle<()>,
}

/// Reader adapter used at image-codec I/O boundaries. It cannot interrupt one already-running
/// OS read or a codec's internal CPU loop, but it makes cancellation observable before and after
/// every decoder read/seek so a stale preview does not wait for another full input pass.
struct CancelableImageReader<R> {
    reader: R,
    cancel_cb: Option<CancelCallback>,
}

impl<R> CancelableImageReader<R> {
    fn new(reader: R, cancel_cb: Option<CancelCallback>) -> Self {
        Self { reader, cancel_cb }
    }

    fn cancelled_error() -> io::Error {
        io::Error::other("preview cancelled")
    }
}

impl<R: Read> Read for CancelableImageReader<R> {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        if cancel_requested(self.cancel_cb) {
            return Err(Self::cancelled_error());
        }
        let read = self.reader.read(buffer)?;
        if cancel_requested(self.cancel_cb) {
            return Err(Self::cancelled_error());
        }
        Ok(read)
    }
}

impl<R: Seek> Seek for CancelableImageReader<R> {
    fn seek(&mut self, position: SeekFrom) -> io::Result<u64> {
        if cancel_requested(self.cancel_cb) {
            return Err(Self::cancelled_error());
        }
        let offset = self.reader.seek(position)?;
        if cancel_requested(self.cancel_cb) {
            return Err(Self::cancelled_error());
        }
        Ok(offset)
    }
}

static CALLBACK: Mutex<Option<Callback>> = Mutex::new(None);
static HOOK_THREAD: Mutex<Option<std::thread::JoinHandle<()>>> = Mutex::new(None);
static HOOK_TID: AtomicU32 = AtomicU32::new(0);
static SPACE_HELD: AtomicBool = AtomicBool::new(false);
static F5_HELD: AtomicBool = AtomicBool::new(false);
static F11_HELD: AtomicBool = AtomicBool::new(false);
static PREVIEW_VISIBLE: AtomicBool = AtomicBool::new(false);
static PREVIEW_VISIBILITY_GENERATION: AtomicU64 = AtomicU64::new(0);
const WM_QL_PREVIEW: u32 = WM_APP + 1;
const WM_QL_CLOSE: u32 = WM_APP + 3;
const WM_QL_ZOOM_IN: u32 = WM_APP + 4;
const WM_QL_ZOOM_OUT: u32 = WM_APP + 5;
const WM_QL_SWITCH_DELAYED: u32 = WM_APP + 6;
const WM_QL_RELOAD: u32 = WM_APP + 7;
const WM_QL_FULLSCREEN: u32 = WM_APP + 8;
const WM_QL_CANCEL_SWITCH: u32 = WM_APP + 9;
const SWITCH_TIMER_ID: usize = 1;
static SWITCH_TIMER_ARMED: AtomicUsize = AtomicUsize::new(0);
static SWITCH_GENERATION: AtomicU64 = AtomicU64::new(0);
static SWITCH_TIMER_GENERATION: AtomicU64 = AtomicU64::new(0);
static SELECTION_CANCEL_GENERATION: AtomicU64 = AtomicU64::new(0);
static SELECTION_WORKER: Mutex<Option<SelectionWorker>> = Mutex::new(None);
static SVG_FONT_DATABASE: OnceLock<Arc<resvg::usvg::fontdb::Database>> = OnceLock::new();

thread_local! {
    static SHELL_WINDOWS_CACHE: std::cell::RefCell<Option<IShellWindows>> = const { std::cell::RefCell::new(None) };
}

// Borrow the thread-affine apartment so cached interfaces are released before COM teardown,
// including when a worker unwinds. The borrow also prevents moving this scope to another thread.
struct ShellWindowsCacheScope<'a> {
    _apartment: &'a win32::com::StaApartment,
}

impl Drop for ShellWindowsCacheScope<'_> {
    fn drop(&mut self) {
        // Drop the owned interface outside the RefCell borrow, while the apartment is still live.
        let cached = SHELL_WINDOWS_CACHE.with(|cache| cache.borrow_mut().take());
        drop(cached);
    }
}

// A valid extended Windows path may contain 32,767 UTF-16 units, each requiring up to four UTF-8 bytes.
const MAX_FFI_STRING_BYTES: usize = 128 * 1024;
const MAX_FFI_MAGIC_BYTES: usize = 4096;
// Highlight text is already bounded by the managed MaxHighlightedChars gate (256K UTF-16 chars).
const MAX_HIGHLIGHT_TEXT_BYTES: usize = 1024 * 1024;
const MAX_LOGICAL_NAME_BYTES: usize = 4 * 255;
const MAX_SHELL_SELECTION_PATH_BYTES: usize = 4 * 32_767;
const MAX_SHELL_NEIGHBOR_FILTER_BYTES: usize = 1024;
const MAX_SHELL_NEIGHBOR_EXTENSION_BYTES: usize = 16;
const MAX_SHELL_NEIGHBOR_ITEMS: i32 = 20_000;
const SHELL_NEIGHBOR_TIMEOUT: Duration = Duration::from_millis(600);
// A speculative lookup shares the Shell worker with real navigation, so it gives up early.
const SHELL_NEIGHBOR_PEEK_TIMEOUT: Duration = Duration::from_millis(200);
const MAX_SHELL_NEIGHBOR_PEEK_ITEMS: usize = 32;
/// `ql_shell_neighbor` result when the Shell view cannot answer.
const SHELL_NEIGHBOR_UNAVAILABLE: i32 = -1;
const MAX_OFFICE_IMAGE_REF_BYTES: usize = 2048;
const MAX_NATIVE_IMAGE_DECODE_PIXELS: u64 = 48_000_000;
const MAX_NATIVE_IMAGE_DECODE_PEAK_BYTES: u64 = 896 * 1024 * 1024;
const MAX_ANIMATED_SOURCE_PIXELS: u64 = 16_000_000;
const MAX_ANIMATED_FRAME_DIMENSION: u32 = 1024;
const MAX_ANIMATED_FRAMES: usize = 120;
const MAX_ANIMATED_FRAME_BYTES: usize = 64 * 1024 * 1024;
const MAX_ANIMATION_HANDLE_INPUT_BYTES: u64 = 256 * 1024 * 1024;

/// Send a tagged UTF-16 string back to the managed host.
fn emit(msg: &str) {
    let cb = CALLBACK.lock().ok().and_then(|guard| *guard);
    if let Some(cb) = cb {
        let mut wide: Vec<u16> = msg.encode_utf16().collect();
        wide.push(0);
        // SAFETY: The registered callback remains callable; wide is nul-terminated and live
        // until it returns. The callback must copy the data if it needs to retain it.
        unsafe { cb(wide.as_ptr()) };
    }
}

/// Register the managed callback (a function pointer obtained from a kept-alive delegate).
///
/// # Safety
/// A registered callback must remain callable from worker threads until every producer is
/// stopped and every in-flight call has returned, including after replacement or removal.
/// It must not unwind across the C ABI. The UTF-16 argument is NUL-terminated and valid only
/// during invocation; the callback must copy it before retaining its contents. Do not call
/// blocking native lifecycle methods from the callback, as they may join the invoking thread.
#[no_mangle]
pub unsafe extern "C" fn ql_set_callback(cb: Option<Callback>) {
    if let Ok(mut slot) = CALLBACK.lock() {
        *slot = cb;
    }
}

/// Let the App tell native when the preview window is open. While visible, Space closes the preview.
/// Selection changes are still accepted only when Explorer is the foreground window.
#[no_mangle]
pub extern "C" fn ql_set_preview_visible(visible: i32) {
    ffi_void_boundary(|| {
        let is_visible = visible != 0;
        PREVIEW_VISIBLE.store(is_visible, Ordering::SeqCst);
        let visibility_generation =
            PREVIEW_VISIBILITY_GENERATION.fetch_add(1, Ordering::SeqCst) + 1;
        SWITCH_GENERATION.fetch_add(1, Ordering::SeqCst);
        if !is_visible {
            SELECTION_CANCEL_GENERATION.fetch_add(1, Ordering::SeqCst);
            let tid = HOOK_TID.load(Ordering::SeqCst);
            if tid != 0 {
                // SAFETY: This private message carries only an integer generation, not a pointer.
                unsafe {
                    let _ = PostThreadMessageW(
                        tid,
                        WM_QL_CANCEL_SWITCH,
                        WPARAM(visibility_generation as usize),
                        LPARAM(0),
                    );
                }
            }
        }
    });
}

/// Install the low-level keyboard hook on a dedicated thread with a message pump.
#[no_mangle]
pub extern "C" fn ql_start() -> i32 {
    ffi_boundary(|| {
        start_selection_worker();
        let Ok(mut runtime) = HOOK_THREAD.lock() else {
            stop_selection_worker();
            return -8;
        };
        if runtime.is_some() {
            return 2;
        }
        let (ready_tx, ready_rx) = mpsc::sync_channel(1);
        let thread = std::thread::spawn(move || hook_thread(ready_tx));
        *runtime = Some(thread);
        drop(runtime);
        match ready_rx.recv_timeout(Duration::from_secs(5)) {
            Ok(true) => 1,
            _ => {
                ql_stop();
                -8
            }
        }
    })
}

#[no_mangle]
pub extern "C" fn ql_stop() -> i32 {
    ffi_boundary(|| {
        let thread = HOOK_THREAD
            .lock()
            .ok()
            .and_then(|mut runtime| runtime.take());
        let Some(thread) = thread else {
            stop_selection_worker();
            return 1;
        };
        let tid = HOOK_TID.load(Ordering::SeqCst);
        if tid != 0 {
            // SAFETY: WM_QUIT has no pointer payload and targets the tracked pump thread.
            unsafe {
                let _ = PostThreadMessageW(tid, WM_QUIT, WPARAM(0), LPARAM(0));
            }
        }
        let _ = thread.join();
        HOOK_TID.store(0, Ordering::SeqCst);
        SPACE_HELD.store(false, Ordering::SeqCst);
        F5_HELD.store(false, Ordering::SeqCst);
        F11_HELD.store(false, Ordering::SeqCst);
        PREVIEW_VISIBLE.store(false, Ordering::SeqCst);
        PREVIEW_VISIBILITY_GENERATION.fetch_add(1, Ordering::SeqCst);
        SWITCH_TIMER_ARMED.store(0, Ordering::SeqCst);
        SWITCH_GENERATION.fetch_add(1, Ordering::SeqCst);
        SELECTION_CANCEL_GENERATION.fetch_add(1, Ordering::SeqCst);
        stop_selection_worker();
        1
    })
}

fn hook_thread(ready_tx: mpsc::SyncSender<bool>) {
    let _apartment = match win32::com::StaApartment::initialize() {
        Ok(apartment) => apartment,
        Err(error) => {
            emit(&format!("HOOK_FAILED\tCOM\t{}", error.code().0));
            let _ = ready_tx.send(false);
            return;
        }
    };
    // SAFETY: Hooks/timers are installed and removed on this pump thread; callback structs
    // are supplied by Windows, MSG is local writable storage, and messages carry no pointers.
    unsafe {
        HOOK_TID.store(GetCurrentThreadId(), Ordering::SeqCst);

        let keyboard_hook = match SetWindowsHookExW(WH_KEYBOARD_LL, Some(keyboard_proc), None, 0) {
            Ok(h) => h,
            Err(e) => {
                emit(&format!("HOOK_FAILED\tKEYBOARD\t{}", e.code().0));
                let _ = ready_tx.send(false);
                HOOK_TID.store(0, Ordering::SeqCst);
                return;
            }
        };
        let mouse_hook = match SetWindowsHookExW(WH_MOUSE_LL, Some(mouse_proc), None, 0) {
            Ok(h) => h,
            Err(e) => {
                emit(&format!("HOOK_DEGRADED\tMOUSE\t{}", e.code().0));
                HHOOK(std::ptr::null_mut())
            }
        };
        emit("HOOK_READY");
        let _ = ready_tx.send(true);

        let mut msg = MSG::default();
        loop {
            let result = GetMessageW(&mut msg, None, 0, 0).0;
            if result == 0 {
                break;
            }
            if result == -1 {
                emit("HOOK_FAILED\tPUMP\t-1");
                break;
            }
            match msg.message {
                WM_QL_PREVIEW => {
                    invalidate_switch_timer();
                    request_selection("OPEN");
                }
                WM_QL_SWITCH_DELAYED => {
                    // Delayed switch: Explorer needs a beat to update its selection after the arrow key.
                    // Use a thread timer so repeated arrow/mouse events do not block this message pump.
                    if accepts_switch_event(
                        msg.wParam.0 as u64,
                        PREVIEW_VISIBILITY_GENERATION.load(Ordering::SeqCst),
                        PREVIEW_VISIBLE.load(Ordering::SeqCst),
                    ) {
                        let generation = SWITCH_GENERATION.fetch_add(1, Ordering::SeqCst) + 1;
                        SWITCH_TIMER_GENERATION.store(generation, Ordering::SeqCst);
                        SWITCH_TIMER_ARMED.store(1, Ordering::SeqCst);
                        let _ = SetTimer(None, SWITCH_TIMER_ID, 80, Some(switch_timer_proc));
                    }
                }
                WM_QL_CANCEL_SWITCH => {
                    let generation = msg.wParam.0 as u64;
                    if generation == PREVIEW_VISIBILITY_GENERATION.load(Ordering::SeqCst) {
                        cancel_switch_timer();
                    }
                }
                WM_QL_CLOSE => {
                    invalidate_switch_timer();
                    emit("CLOSE");
                }
                WM_QL_ZOOM_IN => emit("ZOOM_IN"),
                WM_QL_ZOOM_OUT => emit("ZOOM_OUT"),
                WM_QL_RELOAD => emit("RELOAD"),
                WM_QL_FULLSCREEN => emit("FULLSCREEN"),
                _ => {}
            }
            let _ = TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        if SWITCH_TIMER_ARMED.swap(0, Ordering::SeqCst) != 0 {
            let _ = KillTimer(None, SWITCH_TIMER_ID);
        }
        let _ = UnhookWindowsHookEx(keyboard_hook);
        if !mouse_hook.0.is_null() {
            let _ = UnhookWindowsHookEx(mouse_hook);
        }
        HOOK_TID.store(0, Ordering::SeqCst);
        emit("HOOK_STOPPED");
    }
}

unsafe extern "system" fn switch_timer_proc(_hwnd: HWND, _msg: u32, id: usize, _tick: u32) {
    // SAFETY: Windows invokes this callback on the pump thread that owns this thread timer.
    let _ = unsafe { KillTimer(None, id) };
    let generation = SWITCH_TIMER_GENERATION.load(Ordering::SeqCst);
    if SWITCH_TIMER_ARMED.swap(0, Ordering::SeqCst) != 0
        && SWITCH_GENERATION.load(Ordering::SeqCst) == generation
        && PREVIEW_VISIBLE.load(Ordering::SeqCst)
    {
        request_selection("SWITCH");
    }
}

/// Keep Explorer COM calls off the hook message pump. The bounded channel deliberately drops a
/// request while one read and one newer request are already in flight; the App's switch debounce
/// then coalesces the resulting intent and the next physical key can request a fresh selection.
fn request_selection(tag: &'static str) {
    let Ok(worker) = SELECTION_WORKER.lock() else {
        return;
    };
    let Some(worker) = worker.as_ref() else {
        return;
    };
    let _ = worker.sender.try_send(SelectionRequest::Read {
        tag,
        cancel_generation: SELECTION_CANCEL_GENERATION.load(Ordering::SeqCst),
    });
}

fn accepts_selection_request(
    request_cancel_generation: u64,
    current_cancel_generation: u64,
    tag: &str,
    preview_visible: bool,
) -> bool {
    request_cancel_generation == current_cancel_generation && (tag != "SWITCH" || preview_visible)
}

fn start_selection_worker() {
    let Ok(mut slot) = SELECTION_WORKER.lock() else {
        return;
    };
    if slot.is_some() {
        return;
    }
    let (sender, receiver) = mpsc::sync_channel(1);
    let pending_selection = Arc::new(Mutex::new(None));
    let worker_selection = Arc::clone(&pending_selection);
    // All Shell interfaces stay on this fresh worker's COM apartment; requests
    // and callbacks carry owned data, and COM teardown occurs on the same thread.
    let thread = std::thread::spawn(move || {
        let Ok(_apartment) = win32::com::StaApartment::initialize() else {
            return;
        };
        let _cache_scope = ShellWindowsCacheScope {
            _apartment: &_apartment,
        };
        while let Ok(request) = receiver.recv() {
            match request {
                SelectionRequest::Read {
                    tag,
                    cancel_generation,
                } if accepts_selection_request(
                    cancel_generation,
                    SELECTION_CANCEL_GENERATION.load(Ordering::SeqCst),
                    tag,
                    PREVIEW_VISIBLE.load(Ordering::SeqCst),
                ) =>
                {
                    do_selection_and_emit(tag)
                }
                SelectionRequest::Neighbor(request) => {
                    // SAFETY: The lookup runs on the initialized Shell STA. All HWNDs are borrowed.
                    let neighbor = unsafe { find_shell_neighbor(&request) }
                        .unwrap_or(ShellNeighbor::Unavailable);
                    // A caller that timed out has dropped its receiver; the answer is discarded.
                    let _ = request.reply.try_send(neighbor);
                }
                SelectionRequest::Read { .. } | SelectionRequest::ApplySelection => {}
                SelectionRequest::Stop => break,
            }
            let selection = worker_selection
                .lock()
                .ok()
                .and_then(|mut slot| slot.take());
            if let Some(selection) = selection {
                // SAFETY: The update runs on the initialized Shell STA. All HWNDs are borrowed.
                let _ = unsafe { apply_shell_selection(selection) };
            }
        }
    });
    *slot = Some(SelectionWorker {
        sender,
        pending_selection,
        thread,
    });
}

fn stop_selection_worker() {
    let Ok(mut slot) = SELECTION_WORKER.lock() else {
        return;
    };
    let Some(worker) = slot.take() else {
        return;
    };
    // A blocking stop is intentional: it lets one in-flight COM read release its apartment and
    // keeps ql_stop's ownership/teardown boundary deterministic.
    let _ = worker.sender.send(SelectionRequest::Stop);
    drop(slot);
    let _ = worker.thread.join();
}

unsafe fn cancel_switch_timer() {
    if SWITCH_TIMER_ARMED.swap(0, Ordering::SeqCst) != 0 {
        // SAFETY: The caller is the hook pump; the ID refers to its thread-local timer.
        let _ = unsafe { KillTimer(None, SWITCH_TIMER_ID) };
    }
}

unsafe fn invalidate_switch_timer() {
    SWITCH_GENERATION.fetch_add(1, Ordering::SeqCst);
    // SAFETY: The caller is the hook pump that owns the switch timer.
    unsafe { cancel_switch_timer() };
}

fn accepts_switch_event(
    message_visibility_generation: u64,
    current_visibility_generation: u64,
    preview_visible: bool,
) -> bool {
    preview_visible && message_visibility_generation == current_visibility_generation
}

/// Native owns Esc only in Explorer. WinUI routes preview-window Esc through its controls first;
/// HWND class names cannot identify focus inside a XAML search box.
fn esc_close_should_fire(
    explorer_foreground: bool,
    preview_visible: bool,
    foreground_text_input: bool,
) -> bool {
    explorer_foreground && preview_visible && !foreground_text_input
}

/// Keep this callback cheap: classify the key, post a thread message, return immediately.
/// No allocations, no locks, no callback into managed code — all of that happens on the pump thread.
unsafe extern "system" fn keyboard_proc(code: i32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    if code == HC_ACTION as i32 {
        // SAFETY: For HC_ACTION Windows supplies a live, aligned KBDLLHOOKSTRUCT for this callback.
        let kb = unsafe { &*(lparam.0 as *const KBDLLHOOKSTRUCT) };
        let tid = HOOK_TID.load(Ordering::SeqCst);
        let m = wparam.0 as u32;
        let is_down = m == WM_KEYDOWN || m == WM_SYSKEYDOWN;
        let is_up = m == WM_KEYUP || m == WM_SYSKEYUP;
        // SAFETY: These queries run on the hook thread and use only Win32 handles and local buffers.
        let bare_key = !unsafe { modifier_key_down() };
        // SAFETY: The queried HWND is used only for synchronous window-class lookup.
        let shell_view = unsafe { foreground_shell_view() };
        let explorer_foreground = shell_view.is_some();
        // SAFETY: Focus queries write to bounded local GUITHREADINFO/class-name buffers.
        let text_input_active =
            shell_view.is_some_and(|kind| unsafe { foreground_keeps_keys(kind) });

        if kb.vkCode == VK_SPACE_U32 {
            if is_down
                && explorer_foreground
                && bare_key
                && !text_input_active
                && !SPACE_HELD.swap(true, Ordering::SeqCst)
            {
                let message = if PREVIEW_VISIBLE.load(Ordering::SeqCst) {
                    WM_QL_CLOSE
                } else {
                    WM_QL_PREVIEW
                };
                // SAFETY: The message carries only integer values; no borrowed pointer escapes.
                let _ = unsafe { PostThreadMessageW(tid, message, WPARAM(0), LPARAM(0)) };
            } else if is_up {
                SPACE_HELD.store(false, Ordering::SeqCst);
            }
        } else if matches!(
            kb.vkCode,
            VK_LEFT_U32 | VK_UP_U32 | VK_RIGHT_U32 | VK_DOWN_U32
        ) {
            if is_down
                && explorer_foreground
                && bare_key
                && !text_input_active
                && PREVIEW_VISIBLE.load(Ordering::SeqCst)
            {
                let generation = PREVIEW_VISIBILITY_GENERATION.load(Ordering::SeqCst);
                // SAFETY: This private message carries an integer generation, not a pointer.
                let _ = unsafe {
                    PostThreadMessageW(
                        tid,
                        WM_QL_SWITCH_DELAYED,
                        WPARAM(generation as usize),
                        LPARAM(0),
                    )
                };
            }
        } else if kb.vkCode == VK_ESCAPE_U32 {
            let preview_visible = PREVIEW_VISIBLE.load(Ordering::SeqCst);
            if is_down
                && esc_close_should_fire(explorer_foreground, preview_visible, text_input_active)
            {
                // SAFETY: This private message has no pointer payload.
                let _ = unsafe { PostThreadMessageW(tid, WM_QL_CLOSE, WPARAM(0), LPARAM(0)) };
            }
        } else if matches!(kb.vkCode, VK_OEM_PLUS_U32 | VK_ADD_U32) {
            if is_down
                && explorer_foreground
                && bare_key
                && !text_input_active
                && PREVIEW_VISIBLE.load(Ordering::SeqCst)
            {
                // SAFETY: This private message has no pointer payload.
                let _ = unsafe { PostThreadMessageW(tid, WM_QL_ZOOM_IN, WPARAM(0), LPARAM(0)) };
            }
        } else if matches!(kb.vkCode, VK_OEM_MINUS_U32 | VK_SUBTRACT_U32) {
            if is_down
                && explorer_foreground
                && bare_key
                && !text_input_active
                && PREVIEW_VISIBLE.load(Ordering::SeqCst)
            {
                // SAFETY: This private message has no pointer payload.
                let _ = unsafe { PostThreadMessageW(tid, WM_QL_ZOOM_OUT, WPARAM(0), LPARAM(0)) };
            }
        } else if kb.vkCode == VK_F5_U32 {
            if is_down
                && bare_key
                && PREVIEW_VISIBLE.load(Ordering::SeqCst)
                && !F5_HELD.swap(true, Ordering::SeqCst)
            {
                // SAFETY: This private message has no pointer payload.
                let _ = unsafe { PostThreadMessageW(tid, WM_QL_RELOAD, WPARAM(0), LPARAM(0)) };
            } else if is_up {
                F5_HELD.store(false, Ordering::SeqCst);
            }
        } else if kb.vkCode == VK_F11_U32 {
            if is_down
                && bare_key
                && PREVIEW_VISIBLE.load(Ordering::SeqCst)
                && !F11_HELD.swap(true, Ordering::SeqCst)
            {
                // SAFETY: This private message has no pointer payload.
                let _ = unsafe { PostThreadMessageW(tid, WM_QL_FULLSCREEN, WPARAM(0), LPARAM(0)) };
            } else if is_up {
                F11_HELD.store(false, Ordering::SeqCst);
            }
        }
    }
    // SAFETY: Forward the original Windows callback arguments without dereferencing lparam.
    unsafe { CallNextHookEx(None, code, wparam, lparam) }
}

unsafe fn foreground_shell_view() -> Option<ShellViewKind> {
    // SAFETY: GetForegroundWindow takes no pointers and transfers no HWND ownership.
    let foreground = unsafe { GetForegroundWindow() };
    if foreground.0.is_null() {
        return None;
    }
    // SAFETY: The HWND is only passed back to Win32 for synchronous Shell-window checks.
    unsafe { shell_view_kind(foreground) }
}

unsafe fn modifier_key_down() -> bool {
    // SAFETY: These are valid virtual-key constants; queries have no pointer arguments.
    unsafe { key_down(VK_SHIFT_U32) || key_down(VK_CONTROL_U32) || key_down(VK_MENU_U32) }
}

unsafe fn key_down(vk: u32) -> bool {
    // SAFETY: GetAsyncKeyState takes an integer key code and no borrowed storage.
    (unsafe { GetAsyncKeyState(vk as i32) } as u16 & 0x8000) != 0
}

/// Whether the keys belong to what has the focus. In a file dialog only the list of files leaves
/// them to the preview: its other controls are typed into or pressed with Space.
unsafe fn foreground_keeps_keys(kind: ShellViewKind) -> bool {
    // SAFETY: The focus query writes to a bounded local buffer and returns a borrowed HWND.
    let focus = unsafe { foreground_focus() };
    match kind {
        ShellViewKind::FileDialog => !focus.is_some_and(win32::file_dialog::is_file_list),
        ShellViewKind::Explorer | ShellViewKind::Desktop => {
            focus.is_some_and(|focus| is_text_input_class_name(&window_class_name(focus)))
        }
    }
}

unsafe fn foreground_focus() -> Option<HWND> {
    // SAFETY: This query has no pointer arguments and returns a borrowed HWND.
    let foreground = unsafe { GetForegroundWindow() };
    if foreground.0.is_null() {
        return None;
    }

    // SAFETY: Win32 validates the borrowed HWND; no process-ID output pointer is supplied.
    let thread_id = unsafe { GetWindowThreadProcessId(foreground, None) };
    if thread_id == 0 {
        return None;
    }

    let mut info = GUITHREADINFO {
        cbSize: size_of::<GUITHREADINFO>() as u32,
        flags: GUITHREADINFO_FLAGS(0),
        hwndActive: HWND(std::ptr::null_mut()),
        hwndFocus: HWND(std::ptr::null_mut()),
        hwndCapture: HWND(std::ptr::null_mut()),
        hwndMenuOwner: HWND(std::ptr::null_mut()),
        hwndMoveSize: HWND(std::ptr::null_mut()),
        hwndCaret: HWND(std::ptr::null_mut()),
        rcCaret: RECT::default(),
    };
    // SAFETY: info is initialized with the required cbSize and remains writable for this call.
    if unsafe { GetGUIThreadInfo(thread_id, &mut info) }.is_err() {
        return None;
    }

    let focus = if !info.hwndFocus.0.is_null() {
        info.hwndFocus
    } else {
        info.hwndCaret
    };
    (!focus.0.is_null()).then_some(focus)
}

/// Empty for a window that is gone.
fn window_class_name(window: HWND) -> String {
    let mut class_name = [0u16; 128];
    // SAFETY: Win32 receives the bounded mutable array and does not retain it.
    let len = unsafe { GetClassNameW(window, &mut class_name) };
    String::from_utf16_lossy(&class_name[..len.max(0) as usize])
}

fn is_text_input_class_name(name: &str) -> bool {
    matches!(name, "Edit" | "RichEdit20W" | "RichEdit50W" | "RICHEDIT50W")
}

fn is_explorer_window_class_name(name: &str) -> bool {
    matches!(name, "CabinetWClass" | "ExploreWClass")
}

/// Test-only ABI used by smoke-native.ps1 to lock the Explorer rename guard's class filter.
#[doc = include_str!("ffi_pointer_safety.md")]
#[no_mangle]
pub unsafe extern "C" fn ql_test_is_text_input_class(
    class_utf8: *const u8,
    class_len: usize,
) -> i32 {
    ffi_boundary(|| {
        // SAFETY: The export's caller keeps class_utf8 readable and immutable during this call.
        let Some(class_name) = (unsafe { utf8_arg(class_utf8, class_len, 256) }) else {
            return 0;
        };
        if is_text_input_class_name(class_name) {
            1
        } else {
            0
        }
    })
}

#[doc = include_str!("ffi_pointer_safety.md")]
#[no_mangle]
pub unsafe extern "C" fn ql_test_is_explorer_window_class(
    class_utf8: *const u8,
    class_len: usize,
) -> i32 {
    ffi_boundary(|| {
        // SAFETY: The export's caller keeps class_utf8 readable and immutable during this call.
        let Some(class_name) = (unsafe { utf8_arg(class_utf8, class_len, 256) }) else {
            return 0;
        };
        if is_explorer_window_class_name(class_name) {
            1
        } else {
            0
        }
    })
}

unsafe extern "system" fn mouse_proc(code: i32, wparam: WPARAM, lparam: LPARAM) -> LRESULT {
    if code == HC_ACTION as i32
        && PREVIEW_VISIBLE.load(Ordering::SeqCst)
        && wparam.0 as u32 == WM_LBUTTONUP
        // SAFETY: HC_ACTION/WM_LBUTTONUP supplies a live MSLLHOOKSTRUCT for this callback.
        && unsafe { mouse_up_target_is_shell_view(lparam) }
    {
        let tid = HOOK_TID.load(Ordering::SeqCst);
        let generation = PREVIEW_VISIBILITY_GENERATION.load(Ordering::SeqCst);
        // SAFETY: This private message carries an integer generation, not a pointer.
        let _ = unsafe {
            PostThreadMessageW(
                tid,
                WM_QL_SWITCH_DELAYED,
                WPARAM(generation as usize),
                LPARAM(0),
            )
        };
    }
    // SAFETY: Forward the original Windows hook arguments without retaining their storage.
    unsafe { CallNextHookEx(None, code, wparam, lparam) }
}

unsafe fn mouse_up_target_is_shell_view(lparam: LPARAM) -> bool {
    if lparam.0 == 0 {
        return false;
    }
    // SAFETY: The hook callback caller supplies a live, aligned MSLLHOOKSTRUCT.
    let mouse = unsafe { &*(lparam.0 as *const MSLLHOOKSTRUCT) };
    // SAFETY: POINT is passed by value and the resulting HWND is borrowed.
    let hwnd = unsafe { WindowFromPoint(mouse.pt) };
    if hwnd.0.is_null() {
        return false;
    }
    // SAFETY: Win32 validates this borrowed HWND; no pointer payload is passed.
    let root = unsafe { GetAncestor(hwnd, GA_ROOT) };
    // SAFETY: The root HWND is used only for synchronous Shell-window checks.
    unsafe { shell_view_kind(root) }.is_some_and(|kind| {
        !matches!(kind, ShellViewKind::FileDialog) || win32::file_dialog::is_file_list(hwnd)
    })
}

#[derive(Clone, Copy)]
enum ShellViewKind {
    Explorer,
    Desktop,
    /// An Open, Save or folder dialog of any program.
    FileDialog,
}

unsafe fn shell_view_kind(root: HWND) -> Option<ShellViewKind> {
    if root.0.is_null() {
        return None;
    }

    let name = window_class_name(root);
    if is_explorer_window_class_name(&name) {
        return Some(ShellViewKind::Explorer);
    }
    if win32::file_dialog::is_file_dialog(root, &name) {
        return Some(ShellViewKind::FileDialog);
    }
    if !matches!(name.as_str(), "Progman" | "WorkerW") {
        return None;
    }

    // SAFETY: These are synchronous checks of borrowed HWNDs and local PID storage.
    let shell = unsafe { GetShellWindow() };
    if root == shell {
        return Some(ShellViewKind::Desktop);
    }
    if shell.0.is_null() || name != "WorkerW" {
        return None;
    }
    let mut shell_pid = 0;
    let mut root_pid = 0;
    // SAFETY: Both PID pointers refer to initialized, writable locals.
    unsafe {
        GetWindowThreadProcessId(shell, Some(&mut shell_pid));
        GetWindowThreadProcessId(root, Some(&mut root_pid));
    }
    if shell_pid != 0
        && shell_pid == root_pid
        // SAFETY: The finder only reads the Shell-owned root and a static NUL-terminated class name.
        && unsafe { FindWindowExW(Some(root), None, w!("SHELLDLL_DefView"), PCWSTR::null()) }
            .is_ok()
    {
        return Some(ShellViewKind::Desktop);
    }
    None
}

/// Read the current Explorer selection on a fresh STA thread (avoids apartment conflicts with the
/// managed caller). Emits the result through the callback.
#[no_mangle]
pub extern "C" fn ql_get_selection() {
    ffi_void_boundary(|| {
        // Shell interfaces are created/used on this fresh thread's COM apartment.
        let h = std::thread::spawn(|| {
            let Ok(_apartment) = win32::com::StaApartment::initialize() else {
                emit("SELECTION_ERR\tCOM_INIT");
                return;
            };
            let _cache_scope = ShellWindowsCacheScope {
                _apartment: &_apartment,
            };
            do_selection_and_emit("SELECTION");
        });
        let _ = h.join();
    });
}

/// Queue the latest selection update for the preview's original Shell view.
///
/// # Safety
/// `path` must be readable for `path_len` bytes for the duration of this call.
#[no_mangle]
pub unsafe extern "C" fn ql_select_shell_item(
    frame: isize,
    view: isize,
    preview: isize,
    path: *const u8,
    path_len: usize,
) -> i32 {
    ffi_boundary(|| {
        if frame == 0 || view == 0 || preview == 0 || !PREVIEW_VISIBLE.load(Ordering::SeqCst) {
            return 0;
        }
        // SAFETY: The caller keeps the bounded input readable; the worker receives an owned copy.
        let Some(path) = (unsafe {
            ffi::common::owned_utf8_arg(path, path_len, MAX_SHELL_SELECTION_PATH_BYTES)
        }) else {
            return 0;
        };
        let Ok(worker) = SELECTION_WORKER.lock() else {
            return 0;
        };
        let Some(worker) = worker.as_ref() else {
            return 0;
        };
        let Ok(mut pending) = worker.pending_selection.lock() else {
            return 0;
        };
        *pending = Some(SelectionUpdate {
            frame,
            view,
            preview,
            cancel_generation: SELECTION_CANCEL_GENERATION.load(Ordering::SeqCst),
            path,
        });
        drop(pending);
        // An already queued message also drains the latest update after processing.
        match worker.sender.try_send(SelectionRequest::ApplySelection) {
            Ok(()) | Err(mpsc::TrySendError::Full(_)) => 1,
            Err(mpsc::TrySendError::Disconnected(_)) => 0,
        }
    })
}

/// Find, select and return the next item after `path` in the source Shell view's display order.
///
/// With `preview == 0` the call only looks: it never changes the view's selection or focus, does
/// not require a foreground preview, and checks at most `MAX_SHELL_NEIGHBOR_PEEK_ITEMS` items
/// within `SHELL_NEIGHBOR_PEEK_TIMEOUT`. It answers only while `path` is the view's focused item.
///
/// The answer is one path. In a file dialog that hides extensions it may be several with the same
/// name, separated by tabs, with the fields of a selection line (`<first=n>`, `<one-of>`).
///
/// Returns the UTF-8 byte count written to `out_buf`, `0` when the view holds no other matching
/// item, or a negative value when the view cannot answer and the caller should use its own order.
/// `extensions` is an optional `;`-separated list such as `.png;.jpg`; when present, only files
/// with those extensions match. The call blocks for at most `SHELL_NEIGHBOR_TIMEOUT`.
///
/// # Safety
/// `path` must be readable for `path_len` bytes, `extensions` for `extensions_len` bytes (or be
/// null with zero length), and `out_buf` writable for `out_cap` bytes for the duration of this
/// call. The output must not overlap either input.
#[no_mangle]
pub unsafe extern "C" fn ql_shell_neighbor(
    frame: isize,
    view: isize,
    preview: isize,
    path: *const u8,
    path_len: usize,
    delta: i32,
    extensions: *const u8,
    extensions_len: usize,
    out_buf: *mut u8,
    out_cap: usize,
) -> i32 {
    ffi_boundary(|| {
        if frame == 0
            || view == 0
            || delta == 0
            || out_buf.is_null()
            || !PREVIEW_VISIBLE.load(Ordering::SeqCst)
        {
            return SHELL_NEIGHBOR_UNAVAILABLE;
        }
        // SAFETY: The caller keeps the bounded inputs readable; the worker receives owned copies.
        let (path, filter) = unsafe {
            (
                ffi::common::owned_utf8_arg(path, path_len, MAX_SHELL_SELECTION_PATH_BYTES),
                ffi::common::optional_utf8_arg(
                    extensions,
                    extensions_len,
                    MAX_SHELL_NEIGHBOR_FILTER_BYTES,
                ),
            )
        };
        let (Some(path), Some(extensions)) = (path, filter.and_then(parse_extension_filter)) else {
            return SHELL_NEIGHBOR_UNAVAILABLE;
        };
        let sender = match SELECTION_WORKER.lock() {
            Ok(worker) => match worker.as_ref() {
                Some(worker) => worker.sender.clone(),
                None => return SHELL_NEIGHBOR_UNAVAILABLE,
            },
            Err(_) => return SHELL_NEIGHBOR_UNAVAILABLE,
        };
        let timeout = if preview == 0 {
            SHELL_NEIGHBOR_PEEK_TIMEOUT
        } else {
            SHELL_NEIGHBOR_TIMEOUT
        };
        let deadline = Instant::now() + timeout;
        let (reply, answer) = mpsc::sync_channel(1);
        let mut request = SelectionRequest::Neighbor(NeighborRequest {
            frame,
            view,
            preview,
            cancel_generation: SELECTION_CANCEL_GENERATION.load(Ordering::SeqCst),
            path,
            step: delta.signum(),
            extensions,
            deadline,
            reply,
        });
        // The worker queue holds one request; wait briefly behind an in-flight selection read.
        loop {
            match sender.try_send(request) {
                Ok(()) => break,
                Err(mpsc::TrySendError::Full(returned)) if Instant::now() < deadline => {
                    request = returned;
                    std::thread::sleep(Duration::from_millis(2));
                }
                Err(_) => return SHELL_NEIGHBOR_UNAVAILABLE,
            }
        }
        let wait = deadline.saturating_duration_since(Instant::now());
        let neighbor = match answer.recv_timeout(wait) {
            Ok(ShellNeighbor::Found(neighbor)) => neighbor.fields(),
            Ok(ShellNeighbor::None) => return 0,
            Ok(ShellNeighbor::Unavailable) | Err(_) => return SHELL_NEIGHBOR_UNAVAILABLE,
        };
        // SAFETY: The caller guarantees a writable output buffer disjoint from the inputs.
        let written =
            unsafe { ffi::common::write_bytes_out(neighbor.as_bytes(), out_buf, out_cap) };
        if written > 0 {
            written
        } else {
            SHELL_NEIGHBOR_UNAVAILABLE
        }
    })
}

/// Parse `.ext;.ext` into lowercase extensions. An empty filter accepts every item.
fn parse_extension_filter(filter: &str) -> Option<Vec<String>> {
    filter
        .split(';')
        .filter(|extension| !extension.is_empty())
        .map(|extension| {
            (extension.len() > 1
                && extension.len() <= MAX_SHELL_NEIGHBOR_EXTENSION_BYTES
                && extension.starts_with('.')
                && extension[1..]
                    .bytes()
                    .all(|byte| byte.is_ascii_alphanumeric()))
            .then(|| extension.to_ascii_lowercase())
        })
        .collect()
}

fn neighbor_matches_filter(path: &str, extensions: &[String]) -> bool {
    if extensions.is_empty() {
        return true;
    }
    let path = Path::new(path);
    path.extension()
        .and_then(|extension| extension.to_str())
        .is_some_and(|extension| {
            extensions
                .iter()
                .any(|accepted| accepted[1..].eq_ignore_ascii_case(extension))
        })
        && !path.is_dir()
}

/// Indices visited from `start` in display order, wrapping once around the view.
fn neighbor_indices(start: i32, step: i32, count: i32) -> impl Iterator<Item = i32> {
    (1..count.max(1)).map(move |offset| (start + step * offset).rem_euclid(count))
}

/// The selected files in the order of the view.
#[derive(Debug, Default, PartialEq, Eq)]
struct ShellSelection {
    paths: Vec<String>,
    /// Place of the focused file, which is the one to show first.
    first: usize,
    coverage: Coverage,
}

/// How the paths relate to what is selected.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
enum Coverage {
    #[default]
    Exact,
    /// Virtual items or files over the limits are missing.
    Partial,
    /// Some files are only there because they have the name of a selected one.
    SameName,
    /// One item is selected, which is one of these files.
    OneOf,
}

impl ShellSelection {
    /// Angle-bracket fields are ignored by App versions that only understand paths.
    fn fields(&self) -> String {
        let mut line = self.paths.join("\t");
        if self.first > 0 {
            line.push_str(&format!("\t<first={}>", self.first));
        }
        line.push_str(match self.coverage {
            Coverage::Exact => "",
            Coverage::Partial => "\t<partial>",
            Coverage::SameName => "\t<same-name>",
            Coverage::OneOf => "\t<one-of>",
        });
        line
    }
}

fn do_selection_and_emit(tag: &str) {
    // SAFETY: The HWND is borrowed. Preserve the same foreground window used for the COM lookup.
    let foreground = unsafe { GetForegroundWindow() };
    // SAFETY: Only the initialized COM worker and the fresh selection STA call this function.
    match unsafe { get_shell_selection(foreground) } {
        Ok((view, selection))
            if !selection.paths.is_empty() && matches!(tag, "OPEN" | "SWITCH") =>
        {
            emit(&format!(
                "{tag}\t<hwnd={}>\t<view={}>\t{}",
                foreground.0 as usize,
                view.0 as usize,
                selection.fields()
            ))
        }
        Ok((_, selection)) if !selection.paths.is_empty() => {
            emit(&format!("{tag}\t{}", selection.fields()))
        }
        Ok(_) => emit(&format!(
            "{tag}\t<no filesystem selection in the foreground Shell view>"
        )),
        Err(e) => emit(&format!("{tag}_ERR\t{e:?}")),
    }
}

/// Only the foreground desktop, active Explorer tab or file dialog may supply the selected item.
unsafe fn get_shell_selection(foreground: HWND) -> Result<(HWND, ShellSelection)> {
    // SAFETY: The HWND is borrowed for a synchronous window-class lookup.
    let kind = unsafe { shell_view_kind(foreground) };
    if matches!(kind, Some(ShellViewKind::FileDialog)) {
        let Some(dialog) = FileDialog::open(foreground) else {
            return Ok((HWND::default(), ShellSelection::default()));
        };
        let selection = dialog.selection(Instant::now() + SHELL_NEIGHBOR_TIMEOUT);
        return Ok((dialog.view, selection));
    }
    // SAFETY: The view lookup and read run on the same initialized Shell STA.
    let Some((view, hwnd)) = (unsafe { find_shell_view(foreground) })? else {
        return Ok((HWND::default(), ShellSelection::default()));
    };
    // SAFETY: The owned view stays alive on this STA.
    unsafe { read_view_selection(&view) }.map(|selection| (hwnd, selection))
}

unsafe fn find_shell_view(foreground: HWND) -> Result<Option<(IShellView, HWND)>> {
    // SAFETY: The foreground HWND is borrowed and checked without retaining it.
    let Some(kind) = (unsafe { shell_view_kind(foreground) }) else {
        return Ok(None);
    };
    if matches!(kind, ShellViewKind::FileDialog) {
        return Ok(None);
    }
    // SAFETY: The caller runs in an initialized STA; the cache is thread-local.
    let mut shell_windows = unsafe { cached_shell_windows() }?;
    if matches!(kind, ShellViewKind::Desktop) {
        let location = VARIANT::from(CSIDL_DESKTOP as i32);
        let reserved = VARIANT::default();
        let mut desktop_hwnd = 0;
        // SAFETY: The variants and output handle remain valid for the synchronous COM call.
        let desktop = unsafe {
            shell_windows.FindWindowSW(
                &location,
                &reserved,
                SWC_DESKTOP,
                &mut desktop_hwnd,
                SWFO_NEEDDISPATCH,
            )
        }?;
        let provider: IServiceProvider = desktop.cast()?;
        // SAFETY: The Desktop provider and returned view are owned on this STA.
        let view = unsafe { query_shell_view(&provider) }?;
        // SAFETY: The Desktop view remains alive on this STA and returns a borrowed HWND.
        let hwnd = unsafe { view.GetWindow() }?;
        return Ok(Some((view, hwnd)));
    }
    // SAFETY: This query reads child HWNDs of the foreground Explorer frame synchronously.
    let active_tab = unsafe { visible_explorer_tab(foreground) };
    // SAFETY: The COM interface remains owned and is called on its originating STA.
    let count = match unsafe { shell_windows.Count() } {
        Ok(count) => count,
        Err(_) => {
            SHELL_WINDOWS_CACHE.with(|cache| *cache.borrow_mut() = None);
            // SAFETY: Recreate the thread-local COM interface on the same initialized STA.
            shell_windows = unsafe { cached_shell_windows() }?;
            // SAFETY: The recreated interface remains alive on this STA.
            unsafe { shell_windows.Count() }?
        }
    };

    for i in 0..count {
        let idx = VARIANT::from(i);
        // SAFETY: idx is a live VARIANT and shell_windows remains alive on its STA.
        let disp = match unsafe { shell_windows.Item(&idx) } {
            Ok(d) => d,
            Err(_) => continue,
        };
        let wb: IWebBrowser2 = match disp.cast() {
            Ok(w) => w,
            Err(_) => continue,
        };
        // SAFETY: wb owns a valid interface on this STA; HWND is returned by value.
        let hwnd = HWND(unsafe { wb.HWND() }.unwrap_or(SHANDLE_PTR(0)).0 as *mut _);
        if hwnd != foreground {
            continue;
        }
        let Ok(provider) = wb.cast::<IServiceProvider>() else {
            continue;
        };
        // SAFETY: The provider stays alive on this STA and the returned view is owned.
        let Ok(view) = (unsafe { query_shell_view(&provider) }) else {
            continue;
        };
        // SAFETY: The view remains alive on this STA and returns a borrowed HWND.
        let Ok(view_window) = (unsafe { view.GetWindow() }) else {
            continue;
        };
        // Explorer registers multiple COM entries with the same frame HWND. Require the
        // visible view in the active tab; a hidden tab may retain a different selection.
        // SAFETY: HWNDs are used only for synchronous Win32 visibility and ancestry checks.
        if unsafe {
            IsWindowVisible(view_window).as_bool()
                && GetAncestor(view_window, GA_ROOT) == foreground
                && active_tab
                    .is_none_or(|tab| view_window == tab || IsChild(tab, view_window).as_bool())
        } {
            return Ok(Some((view, view_window)));
        }
    }
    Ok(None)
}

fn selection_update_is_current(update: &SelectionUpdate) -> bool {
    shell_request_is_current(update.cancel_generation, update.preview)
}

/// Preview-driven Shell changes apply only while that preview is visible and owns the foreground.
fn shell_request_is_current(cancel_generation: u64, preview: isize) -> bool {
    PREVIEW_VISIBLE.load(Ordering::SeqCst)
        && cancel_generation == SELECTION_CANCEL_GENERATION.load(Ordering::SeqCst)
        // SAFETY: Reads the foreground HWND by value; the handle is not retained.
        && unsafe { GetForegroundWindow().0 as isize == preview }
}

const SHELL_NEIGHBOR_SELECT_FLAGS: i32 = SVSI_SELECT.0
    | SVSI_DESELECTOTHERS.0
    | SVSI_FOCUSED.0
    | SVSI_ENSUREVISIBLE.0
    | SVSI_NOTAKEFOCUS.0;

unsafe fn find_shell_neighbor(request: &NeighborRequest) -> Result<ShellNeighbor> {
    let peek = request.preview == 0;
    let still_current = || {
        Instant::now() < request.deadline
            && if peek {
                PREVIEW_VISIBLE.load(Ordering::SeqCst)
                    && request.cancel_generation
                        == SELECTION_CANCEL_GENERATION.load(Ordering::SeqCst)
            } else {
                shell_request_is_current(request.cancel_generation, request.preview)
            }
    };
    if !still_current() {
        return Ok(ShellNeighbor::Unavailable);
    }
    let frame = HWND(request.frame as *mut _);
    // SAFETY: The borrowed frame is revalidated before its view is used.
    if let Some(dialog) = unsafe { file_dialog_with_view(frame, request.view) } {
        return Ok(dialog.neighbor(
            &request.path,
            request.step,
            |path| neighbor_matches_filter(path, &request.extensions),
            peek,
            still_current,
        ));
    }
    // SAFETY: The borrowed frame is revalidated on the Shell STA before a view is used.
    let Some((view, hwnd)) = (unsafe { find_shell_view(frame) })? else {
        return Ok(ShellNeighbor::Unavailable);
    };
    if hwnd.0 as isize != request.view {
        return Ok(ShellNeighbor::Unavailable);
    }
    let folder_view: IFolderView = view.cast()?;
    // SAFETY: The view owns this Shell folder and both interfaces stay on the STA.
    let folder: IShellFolder = unsafe { folder_view.GetFolder() }?;
    // SAFETY: The folder view is owned on this STA.
    let count = unsafe { folder_view.ItemCount(SVGIO_ALLVIEW) }?;
    if !(1..=MAX_SHELL_NEIGHBOR_ITEMS).contains(&count) {
        return Ok(ShellNeighbor::Unavailable);
    }

    // Item indices follow the view's sort and grouping order. Start from the focused item when it
    // is the previewed file; otherwise (a multi-selection or stale focus) focus that file first.
    let focused_current = || {
        // SAFETY: The folder view and folder remain alive on this STA.
        unsafe { folder_view.GetFocusedItem() }
            .ok()
            .filter(|&index| {
                (0..count).contains(&index)
                // SAFETY: The index was bounds-checked against the same view's item count.
                && unsafe { shell_item_path(&folder_view, &folder, index) }
                    .is_some_and(|path| path.eq_ignore_ascii_case(&request.path))
            })
    };
    let mut start = focused_current();
    if peek && start.is_none() {
        return Ok(ShellNeighbor::Unavailable);
    }
    if start.is_none() {
        // SAFETY: The Shell folder remains alive on its originating STA.
        if let Some(child) = unsafe { resolve_shell_child(&folder, &request.path) }
            .ok()
            .flatten()
        {
            if !still_current() {
                return Ok(ShellNeighbor::Unavailable);
            }
            // SAFETY: The PIDL stays live and refers to an item of the verified view folder.
            let _ = unsafe { view.SelectItem(child.0, SHELL_NEIGHBOR_SELECT_FLAGS as u32) };
            start = focused_current();
        }
    }
    if start.is_none() {
        // SAFETY: Both interfaces stay live on this STA for the bounded view scan.
        start = unsafe {
            find_shell_item_index(&folder_view, &folder, count, &request.path, &still_current)
        };
    }
    let Some(start) = start else {
        return Ok(ShellNeighbor::Unavailable);
    };

    let limit = if peek {
        MAX_SHELL_NEIGHBOR_PEEK_ITEMS
    } else {
        usize::MAX
    };
    for index in neighbor_indices(start, request.step, count).take(limit) {
        if !still_current() {
            return Ok(ShellNeighbor::Unavailable);
        }
        // SAFETY: neighbor_indices yields indices within the view's item count.
        let Some(path) = (unsafe { shell_item_path(&folder_view, &folder, index) }) else {
            continue;
        };
        if !neighbor_matches_filter(&path, &request.extensions) {
            continue;
        }
        if !peek {
            // SAFETY: The index is within the verified view; selection does not take focus.
            unsafe { folder_view.SelectItem(index, SHELL_NEIGHBOR_SELECT_FLAGS as u32) }?;
        }
        return Ok(ShellNeighbor::Found(ShellSelection {
            paths: vec![path],
            ..Default::default()
        }));
    }
    Ok(ShellNeighbor::None)
}

/// The dialog that still shows the folder a preview came from. Another folder has another view.
unsafe fn file_dialog_with_view(frame: HWND, view: isize) -> Option<FileDialog> {
    // SAFETY: The HWND is borrowed for a synchronous window-class lookup.
    matches!(
        unsafe { shell_view_kind(frame) },
        Some(ShellViewKind::FileDialog)
    )
    .then(|| FileDialog::open(frame))
    .flatten()
    .filter(|dialog| dialog.view.0 as isize == view)
}

unsafe fn find_shell_item_index(
    folder_view: &IFolderView,
    folder: &IShellFolder,
    count: i32,
    target: &str,
    still_current: &impl Fn() -> bool,
) -> Option<i32> {
    for index in 0..count {
        if !still_current() {
            return None;
        }
        // SAFETY: `index` is within `0..count` for this verified view on the Shell STA.
        if unsafe { shell_item_path(folder_view, folder, index) }
            .is_some_and(|path| path.eq_ignore_ascii_case(target))
        {
            return Some(index);
        }
    }
    None
}

/// Filesystem path of the view item at `index`, or `None` for virtual items.
unsafe fn shell_item_path(
    folder_view: &IFolderView,
    folder: &IShellFolder,
    index: i32,
) -> Option<String> {
    // SAFETY: Item returns an owned child PIDL, released by the guard.
    let child = PidlGuard(unsafe { folder_view.Item(index) }.ok()?);
    if child.0.is_null() {
        return None;
    }
    // SAFETY: The child PIDL came from this view's folder and stays live for the call.
    let item: IShellItem = unsafe { SHCreateItemWithParent(None, folder, child.0) }.ok()?;
    // SAFETY: The returned CoTaskMem string is owned and released by the guard.
    let path = PwstrGuard(unsafe { item.GetDisplayName(SIGDN_FILESYSPATH) }.ok()?);
    // SAFETY: The Shell-provided, NUL-terminated string stays live through the copy.
    unsafe { path.0.to_string() }.ok()
}

unsafe fn apply_shell_selection(update: SelectionUpdate) -> Result<()> {
    let deadline = Instant::now() + SHELL_NEIGHBOR_TIMEOUT;
    let still_current = || Instant::now() < deadline && selection_update_is_current(&update);
    if !still_current() {
        return Ok(());
    }
    let frame = HWND(update.frame as *mut _);
    // SAFETY: The borrowed frame is revalidated before its view is used.
    if let Some(dialog) = unsafe { file_dialog_with_view(frame, update.view) } {
        dialog.select(&update.path, still_current);
        return Ok(());
    }
    // SAFETY: The borrowed frame is revalidated on the Shell STA before a view is used.
    let Some((view, hwnd)) = (unsafe { find_shell_view(frame) })? else {
        return Ok(());
    };
    if hwnd.0 as isize != update.view {
        return Ok(());
    }

    let folder_view: IFolderView = view.cast()?;
    // SAFETY: The view owns this Shell folder and both interfaces stay on the STA.
    let folder: IShellFolder = unsafe { folder_view.GetFolder() }?;
    // SAFETY: The Shell folder remains alive on its originating STA.
    if let Some(child) = unsafe { resolve_shell_child(&folder, &update.path) }
        .ok()
        .flatten()
    {
        if still_current()
            // SAFETY: The view HWND is borrowed and used only for this synchronous visibility check.
            && unsafe { IsWindowVisible(hwnd).as_bool() }
            // SAFETY: The PIDL stays live and refers to an item of the verified view folder.
            && unsafe { view.SelectItem(child.0, SHELL_NEIGHBOR_SELECT_FLAGS as u32) }.is_ok()
        {
            return Ok(());
        }
    }
    if !still_current()
        // SAFETY: The view HWND is borrowed and used only for this synchronous visibility check.
        || !unsafe { IsWindowVisible(hwnd).as_bool() }
    {
        return Ok(());
    }
    // SAFETY: The folder view is owned on this STA.
    let count = unsafe { folder_view.ItemCount(SVGIO_ALLVIEW) }?;
    if !(1..=MAX_SHELL_NEIGHBOR_ITEMS).contains(&count) {
        return Ok(());
    }
    let index =
        // SAFETY: Both interfaces stay live on this STA for the bounded view scan.
        unsafe { find_shell_item_index(&folder_view, &folder, count, &update.path, &still_current) };
    if let Some(index) = index {
        if still_current()
            // SAFETY: The view HWND is borrowed and used only for this synchronous visibility check.
            && unsafe { IsWindowVisible(hwnd).as_bool() }
        {
            // SAFETY: `index` is within `0..count`; selection updates focus without stealing foreground.
            unsafe { folder_view.SelectItem(index, SHELL_NEIGHBOR_SELECT_FLAGS as u32) }?;
        }
    }
    Ok(())
}

unsafe fn resolve_shell_child(folder: &IShellFolder, target: &str) -> Result<Option<PidlGuard>> {
    let path = Path::new(target);
    let Some(name) = path.file_name().and_then(|name| name.to_str()) else {
        return Ok(None);
    };
    if !path.is_absolute() || name.contains('\0') {
        return Ok(None);
    }
    let name: Vec<u16> = name.encode_utf16().chain([0]).collect();
    let mut child = PidlGuard(std::ptr::null_mut());
    // SAFETY: The name is terminated, child is a writable local, and the acquired PIDL is owned.
    unsafe {
        folder.ParseDisplayName(
            HWND::default(),
            None::<&IBindCtx>,
            PCWSTR(name.as_ptr()),
            None,
            &mut child.0,
            std::ptr::null_mut(),
        )
    }?;
    if child.0.is_null() {
        return Ok(None);
    }
    // SAFETY: The child PIDL was acquired from this folder and stays live for the call.
    let item: IShellItem = unsafe { SHCreateItemWithParent(None, folder, child.0) }?;
    // SAFETY: The item is owned on the current STA and the returned path is released by the guard.
    let item_path = PwstrGuard(unsafe { item.GetDisplayName(SIGDN_FILESYSPATH) }?);
    // SAFETY: The Shell-provided, NUL-terminated string stays live through the copy.
    let item_path = unsafe { item_path.0.to_string() }
        .map_err(|_| Error::from_hresult(HRESULT(0x80070057u32 as i32)))?;
    // A tab may change folders without changing its frame. Match the resolved filesystem path.
    Ok(item_path.eq_ignore_ascii_case(target).then_some(child))
}

struct PidlGuard(*mut windows::Win32::UI::Shell::Common::ITEMIDLIST);

impl Drop for PidlGuard {
    fn drop(&mut self) {
        // SAFETY: ParseDisplayName allocates this owned PIDL with the task allocator.
        unsafe { CoTaskMemFree(Some(self.0.cast())) };
    }
}

unsafe fn visible_explorer_tab(frame: HWND) -> Option<HWND> {
    let mut previous = None;
    // SAFETY: Win32 validates the borrowed handles and the class name is static and terminated.
    while let Ok(tab) = unsafe {
        FindWindowExW(
            Some(frame),
            previous,
            w!("ShellTabWindowClass"),
            PCWSTR::null(),
        )
    } {
        // SAFETY: Tab is a borrowed HWND; the visibility query retains nothing.
        if unsafe { IsWindowVisible(tab) }.as_bool() {
            return Some(tab);
        }
        previous = Some(tab);
    }
    None
}

unsafe fn query_shell_view(sp: &IServiceProvider) -> Result<IShellView> {
    // SAFETY: sp is owned on the current STA and QueryService uses the typed Shell interface IID.
    let browser: IShellBrowser = unsafe { sp.QueryService(&SID_STopLevelBrowser) }?;
    // SAFETY: browser remains alive on the same STA and returns an owned view interface.
    unsafe { browser.QueryActiveShellView() }
}

unsafe fn read_view_selection(view: &IShellView) -> Result<ShellSelection> {
    let folder_view: IFolderView = view.cast()?;
    // Without the view order the Shell puts the focused item first.
    let flags = _SVGIO(SVGIO_SELECTION.0 | SVGIO_FLAG_VIEWORDER.0);
    // SAFETY: folder_view is an owned interface on this STA; the selection flags are valid.
    let items: IShellItemArray = match unsafe { folder_view.Items(flags) } {
        Ok(items) => items,
        // Desktop can report an empty selection as ERROR_NOT_FOUND instead of an empty array.
        Err(error) if error.code() == HRESULT::from_win32(ERROR_NOT_FOUND.0) => {
            return Ok(ShellSelection::default());
        }
        Err(error) => return Err(error),
    };
    // SAFETY: items remains owned and local to this STA.
    let n = unsafe { items.GetCount() }?;
    if n == 0 {
        return Ok(ShellSelection::default());
    }
    // Keep selection work bounded on the Shell STA. Virtual items have no filesystem path.
    const MAX_SELECTED: u32 = 512;
    const MAX_PATH_BYTES: usize = 256 * 1024;
    let mut paths = Vec::new();
    let mut bytes = 0;
    for index in 0..n.min(MAX_SELECTED) {
        // SAFETY: index is below the count of the owned selection array on this STA.
        let Ok(item) = (unsafe { items.GetItemAt(index) }) else {
            continue;
        };
        // SAFETY: The successful Shell call returns a string owned by the guard.
        let Ok(name) = (unsafe { item.GetDisplayName(SIGDN_FILESYSPATH) }) else {
            continue;
        };
        let name = PwstrGuard(name);
        // SAFETY: The Shell-provided string stays live through conversion.
        let Ok(path) = (unsafe { name.0.to_string() }) else {
            continue;
        };
        if path.is_empty() || path.contains(['\t', '\r', '\n']) {
            continue;
        }
        bytes += path.len();
        if bytes > MAX_PATH_BYTES {
            break;
        }
        paths.push(path);
    }
    let mut first = 0;
    if paths.len() > 1 {
        // SAFETY: Both interfaces belong to this view and stay on its originating STA.
        let focus = unsafe {
            let folder: Result<IShellFolder> = folder_view.GetFolder();
            folder.ok().and_then(|folder| {
                let index = folder_view.GetFocusedItem().ok()?;
                (index >= 0)
                    .then(|| shell_item_path(&folder_view, &folder, index))
                    .flatten()
            })
        };
        first = focus
            .and_then(|focused| {
                paths
                    .iter()
                    .position(|path| path.eq_ignore_ascii_case(&focused))
            })
            .unwrap_or(0);
    }
    Ok(ShellSelection {
        first,
        coverage: if !paths.is_empty() && paths.len() < n as usize {
            Coverage::Partial
        } else {
            Coverage::Exact
        },
        paths,
    })
}

unsafe fn cached_shell_windows() -> Result<IShellWindows> {
    SHELL_WINDOWS_CACHE.with(|cache| {
        if let Some(shell_windows) = cache.borrow().as_ref() {
            return Ok(shell_windows.clone());
        }
        // SAFETY: The caller initialized this STA; the typed interface and CLSID are ShellWindows.
        let shell_windows: IShellWindows =
            unsafe { CoCreateInstance(&ShellWindows, None, CLSCTX_ALL) }?;
        *cache.borrow_mut() = Some(shell_windows.clone());
        Ok(shell_windows)
    })
}

struct PwstrGuard(PWSTR);
impl Drop for PwstrGuard {
    fn drop(&mut self) {
        // SAFETY: The guard exclusively owns the CoTaskMem allocation returned by GetDisplayName.
        unsafe {
            CoTaskMemFree(Some(self.0 .0 as *const _));
        }
    }
}

// ── Native image decode ──────────────────────────────────────────────────────────────────────
// Decode common image formats in Rust and return a constrained BGRA raster for the .NET raster host.
// Output layout: [w:u32 LE][h:u32 LE][orig_w:u32 LE][orig_h:u32 LE]
// [decode_ms:u32 LE][resize_ms:u32 LE][convert_ms:u32 LE][premultiplied BGRA bytes].

/// Default target box side, and the side of the square static-raster pixel budget.
const MAX_IMAGE_RASTER_DIMENSION: u32 = 2048;
/// Long or wide images may use a longer edge, still within the same pixel and byte budget.
const MAX_IMAGE_RASTER_EDGE: u32 = 8192;
const MAX_IMAGE_RASTER_PIXELS: u64 =
    MAX_IMAGE_RASTER_DIMENSION as u64 * MAX_IMAGE_RASTER_DIMENSION as u64;
const IMAGE_PACKET_HEADER_BYTES: usize = 28;
const IMAGE_WAVEFORM_WIDTH: u32 = 192;
const IMAGE_WAVEFORM_HEIGHT: u32 = 96;
const IMAGE_WAVEFORM_CHANNELS: usize = 3;
const IMAGE_WAVEFORM_SAMPLE_LIMIT: f64 = 1_000_000.0;
const IMAGE_WAVEFORM_PLANE_BYTES: usize =
    IMAGE_WAVEFORM_WIDTH as usize * IMAGE_WAVEFORM_HEIGHT as usize;
const IMAGE_WAVEFORM_DENSITY_BYTES: usize = IMAGE_WAVEFORM_PLANE_BYTES * IMAGE_WAVEFORM_CHANNELS;
const IMAGE_WAVEFORM_PACKET_HEADER_BYTES: usize = 40;
const MAX_IMAGE_WAVEFORM_PACKET_BYTES: usize = IMAGE_WAVEFORM_PACKET_HEADER_BYTES
    + MAX_IMAGE_RASTER_DIMENSION as usize * MAX_IMAGE_RASTER_DIMENSION as usize * 4
    + IMAGE_WAVEFORM_DENSITY_BYTES;

struct ImageWaveformAccumulator {
    image_width: usize,
    sample_step: usize,
    counts: Vec<u32>,
}

impl ImageWaveformAccumulator {
    fn new(width: u32, height: u32) -> Self {
        let pixel_count = u64::from(width) * u64::from(height);
        // Keep sampling identical to ImageWaveformBuilder: a square-grid stride derived from the
        // one-million-sample budget. The final raster is bounded to 2048x2048 independently.
        let sample_step = ((pixel_count as f64 / IMAGE_WAVEFORM_SAMPLE_LIMIT)
            .sqrt()
            .ceil() as usize)
            .max(1);
        Self {
            image_width: width as usize,
            sample_step,
            counts: vec![0; IMAGE_WAVEFORM_DENSITY_BYTES],
        }
    }

    fn add_straight_rgba(&mut self, pixel_index: usize, rgba: &[u8]) {
        self.add_rgb(pixel_index, rgba[0], rgba[1], rgba[2], rgba[3]);
    }

    fn add_premultiplied_rgba(&mut self, pixel_index: usize, rgba: &[u8]) {
        let alpha = rgba[3];
        if alpha == 0 {
            return;
        }
        self.add_rgb(
            pixel_index,
            unpremultiply_channel(rgba[0], alpha),
            unpremultiply_channel(rgba[1], alpha),
            unpremultiply_channel(rgba[2], alpha),
            alpha,
        );
    }

    fn add_rgb(&mut self, pixel_index: usize, red: u8, green: u8, blue: u8, alpha: u8) {
        if alpha == 0 || self.image_width == 0 {
            return;
        }
        let x = pixel_index % self.image_width;
        let y = pixel_index / self.image_width;
        if !x.is_multiple_of(self.sample_step) || !y.is_multiple_of(self.sample_step) {
            return;
        }

        let column = (x * IMAGE_WAVEFORM_WIDTH as usize / self.image_width)
            .min(IMAGE_WAVEFORM_WIDTH as usize - 1);
        self.add_channel(0, column, red);
        self.add_channel(1, column, green);
        self.add_channel(2, column, blue);
    }

    fn add_channel(&mut self, channel: usize, column: usize, value: u8) {
        let row = IMAGE_WAVEFORM_HEIGHT as usize
            - 1
            - value as usize * (IMAGE_WAVEFORM_HEIGHT as usize - 1) / 255;
        let index =
            channel * IMAGE_WAVEFORM_PLANE_BYTES + row * IMAGE_WAVEFORM_WIDTH as usize + column;
        self.counts[index] = self.counts[index].saturating_add(1);
    }

    fn finish(self, cancel_cb: Option<CancelCallback>) -> Option<Vec<u8>> {
        let maximum = self.counts.iter().copied().max().unwrap_or(0);
        let mut density = vec![0u8; IMAGE_WAVEFORM_DENSITY_BYTES];
        if maximum == 0 {
            return Some(density);
        }

        let denominator = f64::from(maximum + 1).log2();
        for (index, count) in self.counts.into_iter().enumerate() {
            if index % 16_384 == 0 && cancel_requested(cancel_cb) {
                return None;
            }
            density[index] = (255.0 * f64::from(count + 1).log2() / denominator)
                .round_ties_even()
                .clamp(0.0, 255.0) as u8;
        }
        Some(density)
    }
}

fn unpremultiply_channel(value: u8, alpha: u8) -> u8 {
    if alpha == 255 {
        value
    } else {
        (((u32::from(value) * 255 + u32::from(alpha) / 2) / u32::from(alpha)).min(255)) as u8
    }
}

#[derive(Clone, Copy, Eq, PartialEq)]
enum HandleAnimationFormat {
    Gif,
    WebP,
    Png,
}

impl HandleAnimationFormat {
    fn from_logical_name(logical_name: &str) -> Option<Self> {
        match Path::new(logical_name)
            .extension()
            .and_then(|extension| extension.to_str())?
            .to_ascii_lowercase()
            .as_str()
        {
            "gif" => Some(Self::Gif),
            "webp" => Some(Self::WebP),
            "png" => Some(Self::Png),
            _ => None,
        }
    }

    fn image_format(self) -> ImageFormat {
        match self {
            Self::Gif => ImageFormat::Gif,
            Self::WebP => ImageFormat::WebP,
            Self::Png => ImageFormat::Png,
        }
    }
}

#[derive(Clone, Copy)]
struct AnimationHandleRequest {
    source_handle: isize,
    expected_length: u64,
    logical_name_utf8: *const u8,
    logical_name_len: usize,
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
    gif_only: bool,
}

/// # Safety
/// The pointer, callback and borrowed-HANDLE requirements match `ql_preview_text_handle`.
#[allow(clippy::too_many_arguments)]
unsafe fn decode_animation_frames_handle_v2(
    source_handle: isize,
    expected_length: u64,
    logical_name_utf8: *const u8,
    logical_name_len: usize,
    target_width: u32,
    target_height: u32,
    out_buf: *mut u8,
    out_cap: usize,
    out_required: *mut usize,
    cancel_cb: Option<CancelCallback>,
    gif_only: bool,
) -> i32 {
    if out_required.is_null() {
        return QL_ERROR_INVALID_ARGUMENT;
    }
    // SAFETY: The caller supplies an aligned writable scalar, checked non-null above.
    unsafe { *out_required = 0 };
    if out_buf.is_null() && out_cap != 0 {
        return QL_ERROR_INVALID_ARGUMENT;
    }
    let request = AnimationHandleRequest {
        source_handle,
        expected_length,
        logical_name_utf8,
        logical_name_len,
        target_width,
        target_height,
        cancel_cb,
        gif_only,
    };
    let (width, height, frames, truncated) =
        // SAFETY: The caller keeps its HANDLE and immutable logical-name buffer live for this call.
        match unsafe { decode_animation_frames_handle(request) } {
            Ok(decoded) => decoded,
            Err(status) => return status,
        };
    // SAFETY: The caller supplies disjoint output/scalar storage; frames are Rust-owned.
    unsafe {
        write_animation_frames_v2(
            width,
            height,
            &frames,
            truncated,
            out_buf,
            out_cap,
            out_required,
        )
    }
}

/// # Safety
/// The request's input pointer, callback and borrowed-HANDLE requirements match
/// `reopen_handle_input_v2`; output storage is owned by Rust.
unsafe fn decode_animation_frames_handle(
    request: AnimationHandleRequest,
) -> std::result::Result<DecodedAnimationBgra, i32> {
    if request.expected_length > MAX_ANIMATION_HANDLE_INPUT_BYTES {
        return Err(QL_ERROR_LIMIT_EXCEEDED);
    }

    // SAFETY: The caller lends the HANDLE and logical-name storage; reopening creates an owned file.
    let (mut file, logical_name, _, _) = unsafe {
        reopen_handle_input_v2(
            request.source_handle,
            request.expected_length,
            request.logical_name_utf8,
            request.logical_name_len,
            request.cancel_cb,
        )
    }?;
    let format =
        HandleAnimationFormat::from_logical_name(&logical_name).ok_or(QL_ERROR_INVALID_ARGUMENT)?;
    if request.gif_only && format != HandleAnimationFormat::Gif {
        return Err(QL_ERROR_INVALID_ARGUMENT);
    }
    validate_handle_image_dimensions(&mut file, format.image_format(), MAX_ANIMATED_SOURCE_PIXELS)?;

    let decoded = match format {
        HandleAnimationFormat::Gif => decode_gif_frames_bgra_reader(
            file,
            request.target_width,
            request.target_height,
            request.cancel_cb,
        ),
        HandleAnimationFormat::WebP => decode_webp_frames_bgra_reader(
            file,
            request.target_width,
            request.target_height,
            request.cancel_cb,
        ),
        HandleAnimationFormat::Png => decode_png_frames_bgra_reader(
            file,
            request.target_width,
            request.target_height,
            request.cancel_cb,
        ),
    };
    match decoded {
        Some(decoded) if !decoded.2.is_empty() => Ok(decoded),
        _ if cancel_requested(request.cancel_cb) => Err(QL_ERROR_CANCELLED),
        _ => Err(QL_ERROR_MALFORMED),
    }
}

/// Decode bounded GIF animation frames from a borrowed Windows file handle.
/// Output layout matches `ql_decode_gif_frames_sized_cancelable`.
///
/// # Safety
/// The pointer, callback and borrowed-HANDLE requirements match `ql_preview_text_handle`.
#[no_mangle]
pub unsafe extern "C" fn ql_decode_gif_frames_handle(
    source_handle: isize,
    expected_length: u64,
    logical_name_utf8: *const u8,
    logical_name_len: usize,
    target_width: u32,
    target_height: u32,
    out_buf: *mut u8,
    out_cap: usize,
    out_required: *mut usize,
    cancel_cb: Option<CancelCallback>,
) -> i32 {
    // SAFETY: The unsafe export forwards its caller's live HANDLE and disjoint pointer ranges.
    ffi_boundary(|| unsafe {
        decode_animation_frames_handle_v2(
            source_handle,
            expected_length,
            logical_name_utf8,
            logical_name_len,
            target_width,
            target_height,
            out_buf,
            out_cap,
            out_required,
            cancel_cb,
            true,
        )
    })
}

/// Decode a bounded GIF exactly once, then ask the caller for an exact-size output buffer.
/// This avoids repeating the expensive frame decode when the final packet exceeds a guessed
/// managed buffer size.
///
/// # Safety
/// Input, scalar, cancellation and borrowed-HANDLE requirements match `ql_preview_text_handle`.
/// `output_cb` must remain callable and not unwind. Any non-null result must be exclusively
/// writable for the requested initialized byte count in one live allocation until this call returns,
/// disjoint from the logical name, scalar and Rust-owned frame storage. The callback must not
/// invalidate or modify those ranges. A null result is an error and is never dereferenced.
#[no_mangle]
pub unsafe extern "C" fn ql_decode_gif_frames_handle_direct(
    source_handle: isize,
    expected_length: u64,
    logical_name_utf8: *const u8,
    logical_name_len: usize,
    target_width: u32,
    target_height: u32,
    out_required: *mut usize,
    output_cb: Option<AnimationOutputCallback>,
    cancel_cb: Option<CancelCallback>,
) -> i32 {
    // SAFETY: The caller supplies live input/scalar storage and a callback returning exclusive
    // output for the requested size until return; frame storage is separately Rust-owned.
    ffi_boundary(|| unsafe {
        if out_required.is_null() {
            return QL_ERROR_INVALID_ARGUMENT;
        }
        *out_required = 0;
        let request = AnimationHandleRequest {
            source_handle,
            expected_length,
            logical_name_utf8,
            logical_name_len,
            target_width,
            target_height,
            cancel_cb,
            gif_only: true,
        };
        let (width, height, frames, truncated) = match decode_animation_frames_handle(request) {
            Ok(decoded) => decoded,
            Err(status) => return status,
        };
        if cancel_requested(cancel_cb) {
            return QL_ERROR_CANCELLED;
        }
        write_animation_frames_direct(
            width,
            height,
            &frames,
            truncated,
            out_required,
            output_cb,
            cancel_cb,
        )
    })
}

/// Decode bounded GIF, animated WebP, or APNG frames from a borrowed Windows file handle.
/// Output layout matches the existing path-based animation packet exports.
///
/// # Safety
/// The pointer, callback and borrowed-HANDLE requirements match `ql_preview_text_handle`.
#[no_mangle]
pub unsafe extern "C" fn ql_decode_animation_frames_handle(
    source_handle: isize,
    expected_length: u64,
    logical_name_utf8: *const u8,
    logical_name_len: usize,
    target_width: u32,
    target_height: u32,
    out_buf: *mut u8,
    out_cap: usize,
    out_required: *mut usize,
    cancel_cb: Option<CancelCallback>,
) -> i32 {
    // SAFETY: The unsafe export forwards its caller's live HANDLE and disjoint pointer ranges.
    ffi_boundary(|| unsafe {
        decode_animation_frames_handle_v2(
            source_handle,
            expected_length,
            logical_name_utf8,
            logical_name_len,
            target_width,
            target_height,
            out_buf,
            out_cap,
            out_required,
            cancel_cb,
            false,
        )
    })
}

fn validate_handle_image_dimensions<R: Read + Seek>(
    reader: &mut R,
    required_format: ImageFormat,
    max_pixels: u64,
) -> std::result::Result<(u32, u32), i32> {
    reader.seek(SeekFrom::Start(0)).map_err(|_| QL_ERROR_IO)?;
    let image_reader = ImageReader::new(BufReader::new(&mut *reader))
        .with_guessed_format()
        .map_err(|_| QL_ERROR_MALFORMED)?;
    if image_reader.format() != Some(required_format) {
        return Err(QL_ERROR_MALFORMED);
    }
    let (width, height) = image_reader
        .into_dimensions()
        .map_err(|_| QL_ERROR_MALFORMED)?;
    reader.seek(SeekFrom::Start(0)).map_err(|_| QL_ERROR_IO)?;
    if width == 0
        || height == 0
        || should_skip_native_image_decode(width, height)
        || u64::from(width)
            .checked_mul(u64::from(height))
            .is_none_or(|pixels| pixels > max_pixels)
    {
        return Err(QL_ERROR_LIMIT_EXCEEDED);
    }
    Ok((width, height))
}

fn preflight_native_image_packet_length<R: Read + Seek>(
    reader: &mut R,
    required_format: ImageFormat,
    max_pixels: u64,
    target_width: u32,
    target_height: u32,
    include_waveform: bool,
) -> std::result::Result<usize, i32> {
    let (source_width, source_height) =
        validate_handle_image_dimensions(reader, required_format, max_pixels)?;
    let orientation = if required_format == ImageFormat::Jpeg {
        reader.seek(SeekFrom::Start(0)).map_err(|_| QL_ERROR_IO)?;
        jpeg_metadata_from_reader(&mut *reader)
            .map_err(|_| QL_ERROR_MALFORMED)?
            .orientation
    } else {
        None
    };
    reader.seek(SeekFrom::Start(0)).map_err(|_| QL_ERROR_IO)?;
    let (oriented_width, oriented_height) = match orientation {
        Some(5..=8) => (source_height, source_width),
        _ => (source_width, source_height),
    };
    let (width, height) = native_image_target_dimensions(
        oriented_width,
        oriented_height,
        target_width,
        target_height,
    );
    let width = usize::try_from(width).map_err(|_| QL_ERROR_LIMIT_EXCEEDED)?;
    let height = usize::try_from(height).map_err(|_| QL_ERROR_LIMIT_EXCEEDED)?;
    checked_native_image_packet_length(width, height, include_waveform)
        .ok_or(QL_ERROR_LIMIT_EXCEEDED)
}

fn checked_native_image_packet_length(
    width: usize,
    height: usize,
    include_waveform: bool,
) -> Option<usize> {
    let raster_bytes = width.checked_mul(height)?.checked_mul(4)?;
    let fixed_bytes = if include_waveform {
        IMAGE_WAVEFORM_PACKET_HEADER_BYTES.checked_add(IMAGE_WAVEFORM_DENSITY_BYTES)?
    } else {
        IMAGE_PACKET_HEADER_BYTES
    };
    fixed_bytes.checked_add(raster_bytes)
}

#[doc = include_str!("ffi_pointer_safety.md")]
#[no_mangle]
pub unsafe extern "C" fn ql_decode_gif_frames_sized(
    path_utf8: *const u8,
    path_len: usize,
    target_width: u32,
    target_height: u32,
    out: *mut u8,
    out_cap: usize,
) -> i32 {
    // SAFETY: The unsafe export forwards its caller's input/output buffers unchanged.
    ffi_boundary(|| unsafe {
        ql_decode_gif_frames_sized_cancelable(
            path_utf8,
            path_len,
            target_width,
            target_height,
            out,
            out_cap,
            None,
        )
    })
}

#[doc = include_str!("ffi_pointer_safety.md")]
#[no_mangle]
pub unsafe extern "C" fn ql_decode_gif_frames_sized_cancelable(
    path_utf8: *const u8,
    path_len: usize,
    target_width: u32,
    target_height: u32,
    out: *mut u8,
    out_cap: usize,
    cancel_cb: Option<CancelCallback>,
) -> i32 {
    ffi_boundary(|| {
        // SAFETY: The export's caller keeps the input readable and immutable during this call.
        let path = match unsafe { utf8_arg(path_utf8, path_len, MAX_FFI_STRING_BYTES) } {
            Some(s) => s,
            None => return -1,
        };
        if cancel_requested(cancel_cb) {
            return -3;
        }
        let (width, height, frames, truncated) =
            match decode_gif_frames_bgra(path, target_width, target_height, cancel_cb) {
                Some(decoded) => decoded,
                None => return if cancel_requested(cancel_cb) { -3 } else { -2 },
            };
        if cancel_requested(cancel_cb) {
            return -3;
        }
        // SAFETY: The export's output contract supplies exclusive writable storage when sufficient.
        unsafe { write_animation_frames(width, height, frames, truncated, out, out_cap) }
    })
}

/// Path compatibility form of the exact-size, single-decode GIF handoff.
///
/// # Safety
/// `path_utf8` must remain readable and immutable for `path_len` bytes in one live allocation.
/// Non-null `out_required` must be aligned and exclusively writable for one `usize`, disjoint
/// from the path. Null inputs are allowed only on paths that reject them before access.
/// Both callbacks must remain callable for this call and must not unwind. A non-null output
/// callback result must contain initialized bytes and be exclusively writable for the requested
/// byte count in one live
/// allocation until return, disjoint from the path, scalar and Rust-owned frame storage.
/// Callbacks must not invalidate or modify those ranges. A null result is never dereferenced.
#[no_mangle]
pub unsafe extern "C" fn ql_decode_gif_frames_sized_direct(
    path_utf8: *const u8,
    path_len: usize,
    target_width: u32,
    target_height: u32,
    out_required: *mut usize,
    output_cb: Option<AnimationOutputCallback>,
    cancel_cb: Option<CancelCallback>,
) -> i32 {
    // SAFETY: The caller supplies readable input, aligned writable scalar and an output callback
    // providing exclusive storage that remains live until return; no input borrow aliases output.
    ffi_boundary(|| unsafe {
        if out_required.is_null() {
            return QL_ERROR_INVALID_ARGUMENT;
        }
        *out_required = 0;
        let path = match utf8_arg(path_utf8, path_len, MAX_FFI_STRING_BYTES) {
            Some(path) => path,
            None => return QL_ERROR_INVALID_ARGUMENT,
        };
        if cancel_requested(cancel_cb) {
            return QL_ERROR_CANCELLED;
        }
        let (width, height, frames, truncated) =
            match decode_gif_frames_bgra(path, target_width, target_height, cancel_cb) {
                Some(decoded) if !decoded.2.is_empty() => decoded,
                _ if cancel_requested(cancel_cb) => return QL_ERROR_CANCELLED,
                _ => return QL_ERROR_MALFORMED,
            };
        if cancel_requested(cancel_cb) {
            return QL_ERROR_CANCELLED;
        }
        write_animation_frames_direct(
            width,
            height,
            &frames,
            truncated,
            out_required,
            output_cb,
            cancel_cb,
        )
    })
}

#[doc = include_str!("ffi_pointer_safety.md")]
#[no_mangle]
pub unsafe extern "C" fn ql_decode_webp_frames_sized(
    path_utf8: *const u8,
    path_len: usize,
    target_width: u32,
    target_height: u32,
    out: *mut u8,
    out_cap: usize,
) -> i32 {
    // SAFETY: The unsafe export forwards its caller's input/output buffers unchanged.
    ffi_boundary(|| unsafe {
        ql_decode_webp_frames_sized_cancelable(
            path_utf8,
            path_len,
            target_width,
            target_height,
            out,
            out_cap,
            None,
        )
    })
}

#[doc = include_str!("ffi_pointer_safety.md")]
#[no_mangle]
pub unsafe extern "C" fn ql_decode_webp_frames_sized_cancelable(
    path_utf8: *const u8,
    path_len: usize,
    target_width: u32,
    target_height: u32,
    out: *mut u8,
    out_cap: usize,
    cancel_cb: Option<CancelCallback>,
) -> i32 {
    ffi_boundary(|| {
        // SAFETY: The export's caller keeps the input readable and immutable during this call.
        let path = match unsafe { utf8_arg(path_utf8, path_len, MAX_FFI_STRING_BYTES) } {
            Some(s) => s,
            None => return -1,
        };
        if cancel_requested(cancel_cb) {
            return -3;
        }
        let (width, height, frames, truncated) =
            match decode_webp_frames_bgra(path, target_width, target_height, cancel_cb) {
                Some(decoded) => decoded,
                None => return if cancel_requested(cancel_cb) { -3 } else { -2 },
            };
        if cancel_requested(cancel_cb) {
            return -3;
        }
        // SAFETY: The export's output contract supplies exclusive writable storage when sufficient.
        unsafe { write_animation_frames(width, height, frames, truncated, out, out_cap) }
    })
}

#[doc = include_str!("ffi_pointer_safety.md")]
#[no_mangle]
pub unsafe extern "C" fn ql_decode_png_frames_sized_cancelable(
    path_utf8: *const u8,
    path_len: usize,
    target_width: u32,
    target_height: u32,
    out: *mut u8,
    out_cap: usize,
    cancel_cb: Option<CancelCallback>,
) -> i32 {
    ffi_boundary(|| {
        // SAFETY: The export's caller keeps the input readable and immutable during this call.
        let path = match unsafe { utf8_arg(path_utf8, path_len, MAX_FFI_STRING_BYTES) } {
            Some(s) => s,
            None => return -1,
        };
        if cancel_requested(cancel_cb) {
            return -3;
        }
        let (width, height, frames, truncated) =
            match decode_png_frames_bgra(path, target_width, target_height, cancel_cb) {
                Some(decoded) => decoded,
                None => return if cancel_requested(cancel_cb) { -3 } else { -2 },
            };
        // SAFETY: The export's output contract supplies exclusive writable storage when sufficient.
        unsafe { write_animation_frames(width, height, frames, truncated, out, out_cap) }
    })
}

type DecodedImageBgra = (u32, u32, u32, u32, u32, u32, u32, Vec<u8>);

fn decode_image_bgra(
    path: &str,
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
) -> Option<DecodedImageBgra> {
    if cancel_requested(cancel_cb) {
        return None;
    }

    if std::path::Path::new(path)
        .extension()
        .and_then(|extension| extension.to_str())
        .is_some_and(|extension| extension.eq_ignore_ascii_case("svg"))
    {
        return decode_svg_bgra(path, target_width, target_height, cancel_cb);
    }

    let file = fs::File::open(path).ok()?;
    decode_image_bgra_reader(file, path, target_width, target_height, cancel_cb, None)
}

fn decode_image_bgra_reader<R: Read + Seek>(
    reader: R,
    logical_name: &str,
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
    required_format: Option<ImageFormat>,
) -> Option<DecodedImageBgra> {
    decode_image_bgra_reader_internal(
        reader,
        logical_name,
        target_width,
        target_height,
        cancel_cb,
        required_format,
        false,
    )
    .map(|(decoded, _)| decoded)
}

fn decode_image_bgra_reader_with_waveform<R: Read + Seek>(
    reader: R,
    logical_name: &str,
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
    required_format: Option<ImageFormat>,
) -> Option<(DecodedImageBgra, Vec<u8>)> {
    let (decoded, waveform) = decode_image_bgra_reader_internal(
        reader,
        logical_name,
        target_width,
        target_height,
        cancel_cb,
        required_format,
        true,
    )?;
    Some((decoded, waveform?))
}

fn native_image_target_dimensions(
    width: u32,
    height: u32,
    target_width: u32,
    target_height: u32,
) -> (u32, u32) {
    let target_width = if target_width > 0 {
        target_width
    } else {
        MAX_IMAGE_RASTER_DIMENSION
    };
    let target_height = if target_height > 0 {
        target_height
    } else {
        MAX_IMAGE_RASTER_DIMENSION
    };
    let (_, width, height) =
        raster_scale_within_budget(width as f64, height as f64, target_width, target_height);
    (width, height)
}

/// Fit a source into the target box without enlarging it, then shrink further if needed to stay
/// within the static raster pixel budget. Returns the scale and the output dimensions.
fn raster_scale_within_budget(
    width: f64,
    height: f64,
    target_width: u32,
    target_height: u32,
) -> (f64, u32, u32) {
    let target_width = target_width.clamp(1, MAX_IMAGE_RASTER_EDGE);
    let target_height = target_height.clamp(1, MAX_IMAGE_RASTER_EDGE);
    let mut scale = (target_width as f64 / width)
        .min(target_height as f64 / height)
        .min(1.0);
    let pixels = width * height * scale * scale;
    if pixels > MAX_IMAGE_RASTER_PIXELS as f64 {
        scale *= (MAX_IMAGE_RASTER_PIXELS as f64 / pixels).sqrt();
    }
    let rounded = (
        ((width * scale).round() as u32).max(1),
        ((height * scale).round() as u32).max(1),
    );
    if raster_dimensions_within_budget(rounded.0, rounded.1) {
        return (scale, rounded.0, rounded.1);
    }
    // Rounding up both edges can cross the budget; flooring keeps the product inside it.
    (
        scale,
        ((width * scale).floor() as u32).max(1),
        ((height * scale).floor() as u32).max(1),
    )
}

/// Static rasters may have one long edge, but never exceed the square pixel budget.
fn raster_dimensions_within_budget(width: u32, height: u32) -> bool {
    (1..=MAX_IMAGE_RASTER_EDGE).contains(&width)
        && (1..=MAX_IMAGE_RASTER_EDGE).contains(&height)
        && u64::from(width) * u64::from(height) <= MAX_IMAGE_RASTER_PIXELS
}

#[derive(Clone, Copy)]
struct NativeImageDecodeBudgetInput {
    source_width: u32,
    source_height: u32,
    decoded_bytes: u64,
    decoded_bytes_per_pixel: u64,
    target_width: u32,
    target_height: u32,
    orientation: Option<u16>,
    include_waveform: bool,
}

fn checked_native_image_decode_peak_bytes(input: NativeImageDecodeBudgetInput) -> Option<u64> {
    let NativeImageDecodeBudgetInput {
        source_width,
        source_height,
        decoded_bytes,
        decoded_bytes_per_pixel,
        target_width,
        target_height,
        orientation,
        include_waveform,
    } = input;
    if source_width == 0 || source_height == 0 || decoded_bytes_per_pixel == 0 {
        return None;
    }

    let source_pixels = u64::from(source_width).checked_mul(u64::from(source_height))?;
    let color_type_bytes = source_pixels.checked_mul(decoded_bytes_per_pixel)?;
    let source_bytes = decoded_bytes.max(color_type_bytes);
    let (oriented_width, oriented_height) = match orientation {
        Some(5..=8) => (source_height, source_width),
        _ => (source_width, source_height),
    };
    let (width, height) = native_image_target_dimensions(
        oriented_width,
        oriented_height,
        target_width,
        target_height,
    );
    let target_pixels = u64::from(width).checked_mul(u64::from(height))?;
    let target_native_bytes = target_pixels.checked_mul(decoded_bytes_per_pixel)?;
    let target_rgba_bytes = target_pixels.checked_mul(4)?;

    // EXIF orientations 5 and 7 currently compose a flip and a rotation. During that transform
    // the source, flipped image, and rotated image can coexist; the other transforms need at most
    // one additional source-sized image.
    let orientation_source_copies = match orientation {
        Some(5 | 7) => 3,
        Some(2 | 3 | 4 | 6 | 8) => 2,
        _ => 1,
    };
    let orientation_peak = source_bytes.checked_mul(orientation_source_copies)?;

    let resize_native_bytes = if (width, height) == (oriented_width, oriented_height) {
        0
    } else {
        target_native_bytes
    };
    let waveform_bytes = if include_waveform {
        u64::try_from(IMAGE_WAVEFORM_DENSITY_BYTES)
            .ok()?
            .checked_mul(u64::try_from(size_of::<u32>()).ok()?)?
            .checked_add(u64::try_from(IMAGE_WAVEFORM_DENSITY_BYTES).ok()?)?
    } else {
        0
    };
    let conversion_peak = source_bytes
        .checked_add(resize_native_bytes)?
        .checked_add(target_rgba_bytes)?
        .checked_add(target_rgba_bytes)?
        .checked_add(waveform_bytes)?;
    let packet_peak = target_rgba_bytes
        .checked_mul(2)?
        .checked_add(u64::try_from(IMAGE_PACKET_HEADER_BYTES).ok()?)?;

    Some(orientation_peak.max(conversion_peak).max(packet_peak))
}

fn native_image_decode_fits_peak_budget(input: NativeImageDecodeBudgetInput) -> bool {
    checked_native_image_decode_peak_bytes(input)
        .is_some_and(|peak_bytes| peak_bytes <= MAX_NATIVE_IMAGE_DECODE_PEAK_BYTES)
}

fn decode_image_bgra_reader_internal<R: Read + Seek>(
    reader: R,
    logical_name: &str,
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
    required_format: Option<ImageFormat>,
    include_waveform: bool,
) -> Option<(DecodedImageBgra, Option<Vec<u8>>)> {
    let mut reader = CancelableImageReader::new(reader, cancel_cb);
    if cancel_requested(cancel_cb) {
        return None;
    }
    let ext = Path::new(logical_name)
        .extension()
        .and_then(|extension| extension.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    let jpeg_metadata = if matches!(ext.as_str(), "jpg" | "jpeg" | "jpe") {
        let metadata = jpeg_metadata_from_reader(&mut reader).ok()?;
        reader.seek(SeekFrom::Start(0)).ok()?;
        metadata
    } else {
        JpegMetadata::default()
    };
    let guessed = ImageReader::new(BufReader::new(&mut reader))
        .with_guessed_format()
        .ok()?;
    if required_format.is_some_and(|required| guessed.format() != Some(required)) {
        return None;
    }
    let (original_width, original_height) = match jpeg_metadata.dimensions {
        Some(dimensions) => dimensions,
        None => guessed.into_dimensions().ok()?,
    };
    if should_skip_native_image_decode(original_width, original_height) {
        return None;
    }
    if cancel_requested(cancel_cb) {
        return None;
    }

    let decode_start = Instant::now();
    reader.seek(SeekFrom::Start(0)).ok()?;
    let decoder = ImageReader::new(BufReader::new(reader))
        .with_guessed_format()
        .ok()?
        .into_decoder()
        .ok()?;
    let (decoded_width, decoded_height) = decoder.dimensions();
    if should_skip_native_image_decode(decoded_width, decoded_height)
        || !native_image_decode_fits_peak_budget(NativeImageDecodeBudgetInput {
            source_width: decoded_width,
            source_height: decoded_height,
            decoded_bytes: decoder.total_bytes(),
            decoded_bytes_per_pixel: u64::from(decoder.color_type().bytes_per_pixel()),
            target_width,
            target_height,
            orientation: jpeg_metadata.orientation,
            include_waveform,
        })
    {
        return None;
    }
    let mut image = image::DynamicImage::from_decoder(decoder).ok()?;
    let decode_ms = elapsed_ms_u32(decode_start);
    if cancel_requested(cancel_cb) {
        return None;
    }

    if let Some(orientation) = jpeg_metadata.orientation {
        image = apply_exif_orientation(image, orientation);
    }

    let (oriented_width, oriented_height) = (image.width(), image.height());
    if oriented_width == 0 || oriented_height == 0 {
        return None;
    }

    let (width, height) = native_image_target_dimensions(
        oriented_width,
        oriented_height,
        target_width,
        target_height,
    );
    if cancel_requested(cancel_cb) {
        return None;
    }

    let resize_start = Instant::now();
    let raster = if width == oriented_width && height == oriented_height {
        image
    } else {
        image.resize_exact(width, height, image::imageops::FilterType::Triangle)
    };
    let resize_ms = elapsed_ms_u32(resize_start);
    if cancel_requested(cancel_cb) {
        return None;
    }

    let convert_start = Instant::now();
    let mut rgba = raster.to_rgba8();
    if let Some(profile) = jpeg_metadata.icc_profile.as_deref() {
        if !apply_icc_to_srgb_rgba(rgba.as_mut(), profile) {
            return None;
        }
    }
    let mut bgra = Vec::with_capacity((width * height * 4) as usize);
    let mut waveform = include_waveform.then(|| ImageWaveformAccumulator::new(width, height));
    for (index, px) in rgba.chunks_exact(4).enumerate() {
        if index % 65_536 == 0 && cancel_requested(cancel_cb) {
            return None;
        }
        // Density accumulation deliberately shares the final RGBA -> premultiplied BGRA pass.
        // The completed BGRA raster is never scanned again by the native waveform path.
        if let Some(accumulator) = waveform.as_mut() {
            accumulator.add_straight_rgba(index, px);
        }
        let r = px[0] as u32;
        let g = px[1] as u32;
        let b = px[2] as u32;
        let a = px[3] as u32;
        bgra.push(((b * a + 127) / 255) as u8);
        bgra.push(((g * a + 127) / 255) as u8);
        bgra.push(((r * a + 127) / 255) as u8);
        bgra.push(a as u8);
    }
    if cancel_requested(cancel_cb) {
        return None;
    }
    let waveform = match waveform {
        Some(accumulator) => Some(accumulator.finish(cancel_cb)?),
        None => None,
    };
    let convert_ms = elapsed_ms_u32(convert_start);

    Some((
        (
            width,
            height,
            original_width,
            original_height,
            decode_ms,
            resize_ms,
            convert_ms,
            bgra,
        ),
        waveform,
    ))
}

fn decode_gif_frames_bgra(
    path: &str,
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
) -> Option<DecodedAnimationBgra> {
    if cancel_requested(cancel_cb) {
        return None;
    }
    let file = std::fs::File::open(path).ok()?;
    decode_gif_frames_bgra_reader(file, target_width, target_height, cancel_cb)
}

fn decode_gif_frames_bgra_reader<R: Read>(
    reader: R,
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
) -> Option<DecodedAnimationBgra> {
    if cancel_requested(cancel_cb) {
        return None;
    }
    let reader = CancelableImageReader::new(reader, cancel_cb);
    let mut options = gif::DecodeOptions::new();
    options.set_color_output(gif::ColorOutput::RGBA);
    let mut reader = options.read_info(BufReader::new(reader)).ok()?;
    let original_width = u32::from(reader.width());
    let original_height = u32::from(reader.height());
    if should_skip_native_image_decode(original_width, original_height)
        || u64::from(original_width) * u64::from(original_height) > MAX_ANIMATED_SOURCE_PIXELS
    {
        return None;
    }

    let target_width = if target_width > 0 {
        target_width
    } else {
        MAX_ANIMATED_FRAME_DIMENSION
    };
    let target_height = if target_height > 0 {
        target_height
    } else {
        MAX_ANIMATED_FRAME_DIMENSION
    };
    let target_width = target_width.clamp(1, MAX_ANIMATED_FRAME_DIMENSION);
    let target_height = target_height.clamp(1, MAX_ANIMATED_FRAME_DIMENSION);
    let scale = if original_width > target_width || original_height > target_height {
        (target_width as f64 / original_width as f64)
            .min(target_height as f64 / original_height as f64)
    } else {
        1.0
    };
    let width = ((original_width as f64 * scale).round() as u32).max(1);
    let height = ((original_height as f64 * scale).round() as u32).max(1);
    let frame_bytes = (width as usize)
        .checked_mul(height as usize)?
        .checked_mul(4)?;
    let max_frames_by_bytes = (MAX_ANIMATED_FRAME_BYTES / (frame_bytes + 4)).max(1);
    let max_frames = MAX_ANIMATED_FRAMES.min(max_frames_by_bytes);

    let mut decoded = Vec::new();
    let mut canvas = vec![
        0u8;
        (original_width as usize)
            .checked_mul(original_height as usize)?
            .checked_mul(4)?
    ];
    let mut previous_disposal = gif::DisposalMethod::Keep;
    let mut previous_rect = (0u16, 0u16, 0u16, 0u16);
    let mut previous_canvas: Option<Vec<u8>> = None;
    while decoded.len() < max_frames {
        if cancel_requested(cancel_cb) {
            return None;
        }
        apply_gif_disposal(
            &mut canvas,
            previous_disposal,
            previous_rect,
            previous_canvas.take(),
            original_width,
        );
        let frame = match reader.read_next_frame().ok()? {
            Some(frame) => frame,
            None => break,
        };
        if cancel_requested(cancel_cb) {
            return None;
        }
        let delay_ms = u32::from(frame.delay).saturating_mul(10).clamp(20, 1_000);
        let saved_canvas = if frame.dispose == gif::DisposalMethod::Previous {
            Some(canvas.clone())
        } else {
            None
        };
        composite_rgba_over_at(
            &mut canvas,
            &frame.buffer,
            original_width,
            original_height,
            RasterRect {
                left: u32::from(frame.left),
                top: u32::from(frame.top),
                width: u32::from(frame.width),
                height: u32::from(frame.height),
            },
        );
        let rgba = image::RgbaImage::from_raw(original_width, original_height, canvas.clone())?;
        let raster = if width == original_width && height == original_height {
            image::DynamicImage::ImageRgba8(rgba)
        } else {
            image::DynamicImage::ImageRgba8(rgba).resize_exact(
                width,
                height,
                image::imageops::FilterType::Triangle,
            )
        };
        let rgba = raster.to_rgba8();
        let mut bgra = Vec::with_capacity(frame_bytes);
        for (index, px) in rgba.chunks_exact(4).enumerate() {
            if index % 65_536 == 0 && cancel_requested(cancel_cb) {
                return None;
            }
            let r = px[0] as u32;
            let g = px[1] as u32;
            let b = px[2] as u32;
            let a = px[3] as u32;
            bgra.push(((b * a + 127) / 255) as u8);
            bgra.push(((g * a + 127) / 255) as u8);
            bgra.push(((r * a + 127) / 255) as u8);
            bgra.push(a as u8);
        }
        decoded.push((delay_ms, bgra));
        previous_disposal = frame.dispose;
        previous_rect = (frame.left, frame.top, frame.width, frame.height);
        previous_canvas = saved_canvas;
    }
    if cancel_requested(cancel_cb) {
        return None;
    }
    let truncated = if decoded.len() >= max_frames {
        reader.next_frame_info().ok()?.is_some()
    } else {
        false
    };
    if cancel_requested(cancel_cb) {
        return None;
    }
    Some((width, height, decoded, truncated))
}

const MAX_SVG_INPUT_BYTES: u64 = 16 * 1024 * 1024;
const MAX_SVG_MARKUP_TOKENS: usize = 100_000;

fn decode_svg_bgra(
    path: &str,
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
) -> Option<DecodedImageBgra> {
    if fs::metadata(path).ok()?.len() > MAX_SVG_INPUT_BYTES || cancel_requested(cancel_cb) {
        return None;
    }

    let decode_start = Instant::now();
    let data = fs::read(path).ok()?;
    decode_svg_bgra_bytes_timed(&data, target_width, target_height, cancel_cb, decode_start)
}

fn decode_svg_bgra_bytes(
    data: &[u8],
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
) -> Option<DecodedImageBgra> {
    if data.len() as u64 > MAX_SVG_INPUT_BYTES || cancel_requested(cancel_cb) {
        return None;
    }
    decode_svg_bgra_bytes_timed(data, target_width, target_height, cancel_cb, Instant::now())
}

fn decode_svg_bgra_bytes_timed(
    data: &[u8],
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
    decode_start: Instant,
) -> Option<DecodedImageBgra> {
    decode_svg_bgra_bytes_timed_internal(
        data,
        target_width,
        target_height,
        cancel_cb,
        decode_start,
        false,
    )
    .map(|(decoded, _)| decoded)
}

fn decode_svg_bgra_bytes_with_waveform(
    data: &[u8],
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
) -> Option<(DecodedImageBgra, Vec<u8>)> {
    if data.len() as u64 > MAX_SVG_INPUT_BYTES || cancel_requested(cancel_cb) {
        return None;
    }
    let (decoded, waveform) = decode_svg_bgra_bytes_timed_internal(
        data,
        target_width,
        target_height,
        cancel_cb,
        Instant::now(),
        true,
    )?;
    Some((decoded, waveform?))
}

fn decode_svg_bgra_bytes_timed_internal(
    data: &[u8],
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
    decode_start: Instant,
    include_waveform: bool,
) -> Option<(DecodedImageBgra, Option<Vec<u8>>)> {
    if !svg_markup_budget_ok(data, cancel_cb) {
        return None;
    }
    let options = svg_options(&SVG_FONT_DATABASE, cancel_cb);
    let tree = resvg::usvg::Tree::from_data(data, &options).ok()?;
    let original = tree.size();
    let original_width = original.width().ceil() as u32;
    let original_height = original.height().ceil() as u32;
    if original_width == 0 || original_height == 0 || cancel_requested(cancel_cb) {
        return None;
    }
    let decode_ms = elapsed_ms_u32(decode_start);

    let target_width = if target_width > 0 {
        target_width
    } else {
        MAX_IMAGE_RASTER_DIMENSION
    };
    let target_height = if target_height > 0 {
        target_height
    } else {
        MAX_IMAGE_RASTER_DIMENSION
    };
    let (scale, width, height) = raster_scale_within_budget(
        original.width() as f64,
        original.height() as f64,
        target_width,
        target_height,
    );

    let resize_start = Instant::now();
    let mut pixmap = resvg::tiny_skia::Pixmap::new(width, height)?;
    let transform = resvg::tiny_skia::Transform::from_scale(scale as f32, scale as f32);
    resvg::render(&tree, transform, &mut pixmap.as_mut());
    let resize_ms = elapsed_ms_u32(resize_start);
    if cancel_requested(cancel_cb) {
        return None;
    }

    let convert_start = Instant::now();
    let mut bgra = pixmap.take();
    let mut waveform = include_waveform.then(|| ImageWaveformAccumulator::new(width, height));
    for (index, pixel) in bgra.chunks_exact_mut(4).enumerate() {
        if index % 65_536 == 0 && cancel_requested(cancel_cb) {
            return None;
        }
        // tiny-skia exposes premultiplied RGBA. Accumulate straight channel values while this same
        // pass swaps R/B into the final premultiplied BGRA layout.
        if let Some(accumulator) = waveform.as_mut() {
            accumulator.add_premultiplied_rgba(index, pixel);
        }
        pixel.swap(0, 2);
    }
    let waveform = match waveform {
        Some(accumulator) => Some(accumulator.finish(cancel_cb)?),
        None => None,
    };
    let convert_ms = elapsed_ms_u32(convert_start);
    Some((
        (
            width,
            height,
            original_width,
            original_height,
            decode_ms,
            resize_ms,
            convert_ms,
            bgra,
        ),
        waveform,
    ))
}

fn svg_options(
    font_cache: &OnceLock<Arc<resvg::usvg::fontdb::Database>>,
    cancel_cb: Option<CancelCallback>,
) -> resvg::usvg::Options<'_> {
    let mut options = resvg::usvg::Options::default();
    options.image_href_resolver.resolve_data = Box::new(|_, _, _| None);
    options.image_href_resolver.resolve_string = Box::new(|_, _| None);
    let select_font = resvg::usvg::FontResolver::default_font_selector();
    options.font_resolver.select_font = Box::new(move |font, database| {
        if cancel_requested(cancel_cb) {
            return None;
        }
        // The parser invokes this only for text, so geometry-only previews need no font I/O.
        if database.is_empty() {
            *database = font_cache
                .get_or_init(|| {
                    let mut database = resvg::usvg::fontdb::Database::new();
                    database.load_system_fonts();
                    Arc::new(database)
                })
                .clone();
        }
        select_font(font, database)
    });
    options
}

fn svg_markup_budget_ok(data: &[u8], cancel_cb: Option<CancelCallback>) -> bool {
    let mut tokens = 0usize;
    for (index, byte) in data.iter().enumerate() {
        if index % 65_536 == 0 && cancel_requested(cancel_cb) {
            return false;
        }
        if *byte == b'<' {
            tokens += 1;
            if tokens > MAX_SVG_MARKUP_TOKENS {
                return false;
            }
        }
    }
    true
}

fn decode_webp_frames_bgra(
    path: &str,
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
) -> Option<DecodedAnimationBgra> {
    if cancel_requested(cancel_cb) {
        return None;
    }
    let file = std::fs::File::open(path).ok()?;
    if let Some(frames) =
        decode_webp_frames_bgra_reader(file, target_width, target_height, cancel_cb)
    {
        return Some(frames);
    }
    if cancel_requested(cancel_cb) {
        return None;
    }
    let (width, height, _, _, _, _, _, bgra) =
        decode_image_bgra(path, target_width, target_height, cancel_cb)?;
    Some((width, height, vec![(100, bgra)], false))
}

fn decode_webp_frames_bgra_reader<R: Read + Seek>(
    reader: R,
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
) -> Option<DecodedAnimationBgra> {
    if cancel_requested(cancel_cb) {
        return None;
    }
    let reader = CancelableImageReader::new(reader, cancel_cb);
    let decoder = image::codecs::webp::WebPDecoder::new(BufReader::new(reader)).ok()?;
    if !decoder.has_animation() {
        return None;
    }
    decode_animation_frames_bgra(
        decoder.into_frames(),
        target_width,
        target_height,
        cancel_cb,
    )
}

fn decode_png_frames_bgra(
    path: &str,
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
) -> Option<DecodedAnimationBgra> {
    if cancel_requested(cancel_cb) {
        return None;
    }
    let file = std::fs::File::open(path).ok()?;
    decode_png_frames_bgra_reader(file, target_width, target_height, cancel_cb)
}

fn decode_png_frames_bgra_reader<R: Read + Seek>(
    reader: R,
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
) -> Option<DecodedAnimationBgra> {
    if cancel_requested(cancel_cb) {
        return None;
    }
    let reader = CancelableImageReader::new(reader, cancel_cb);
    let decoder = image::codecs::png::PngDecoder::new(BufReader::new(reader)).ok()?;
    let (original_width, original_height) = decoder.dimensions();
    if !decoder.is_apng().ok()?
        || u64::from(original_width) * u64::from(original_height) > MAX_ANIMATED_SOURCE_PIXELS
    {
        return None;
    }
    decode_animation_frames_bgra(
        decoder.apng().ok()?.into_frames(),
        target_width,
        target_height,
        cancel_cb,
    )
}

/// # Safety
/// A sufficient, non-null output must contain initialized bytes in one live allocation,
/// be exclusively writable for `out_cap` bytes
/// and must not alias frame storage for the duration of this call.
unsafe fn write_animation_frames(
    width: u32,
    height: u32,
    frames: Vec<AnimationFrameBgra>,
    truncated: bool,
    out: *mut u8,
    out_cap: usize,
) -> i32 {
    let total = match animation_frames_packet_length(width, height, &frames) {
        Ok(total) => total,
        Err(_) => return -2,
    };
    if total > i32::MAX as usize {
        return -2;
    }
    if out.is_null() || out_cap < total {
        return -(total as i32);
    }

    // SAFETY: The caller supplies exclusive writable storage; total is checked against capacity.
    unsafe {
        let output = std::slice::from_raw_parts_mut(out, total);
        if write_animation_frames_packet(width, height, &frames, truncated, output).is_err() {
            return -2;
        }
    }
    total as i32
}

/// # Safety
/// `out_required` must be non-null, aligned and exclusively writable for one `usize`.
/// A sufficient non-null `out` must be exclusively writable for `out_cap` initialized bytes in
/// one live allocation. Output ranges must be disjoint from each other and every
/// frame allocation, and remain valid for this call.
unsafe fn write_animation_frames_v2(
    width: u32,
    height: u32,
    frames: &[(u32, Vec<u8>)],
    truncated: bool,
    out: *mut u8,
    out_cap: usize,
    out_required: *mut usize,
) -> i32 {
    // SAFETY: The caller supplies an aligned, exclusively writable scalar.
    unsafe { *out_required = 0 };
    let total = match animation_frames_packet_length(width, height, frames) {
        Ok(total) => total,
        Err(AnimationPacketError::Internal) => return QL_ERROR_INTERNAL,
        Err(AnimationPacketError::LimitExceeded) => return QL_ERROR_LIMIT_EXCEEDED,
    };
    // SAFETY: The same caller-owned scalar remains exclusively writable.
    unsafe { *out_required = total };
    if out.is_null() || out_cap < total {
        return QL_ERROR_BUFFER_TOO_SMALL;
    }

    // SAFETY: The caller guarantees exclusive output, disjoint from frames/scalar; total fits.
    let output = unsafe { std::slice::from_raw_parts_mut(out, total) };
    match write_animation_frames_packet(width, height, frames, truncated, output) {
        Ok(()) => QL_OK,
        Err(AnimationPacketError::Internal) => QL_ERROR_INTERNAL,
        Err(AnimationPacketError::LimitExceeded) => QL_ERROR_LIMIT_EXCEEDED,
    }
}

/// # Safety
/// `out_required` must be non-null, aligned and exclusively writable for one `usize`,
/// disjoint from every frame allocation. Callbacks must remain callable and not unwind.
/// A non-null output callback result must contain initialized bytes and be exclusively writable
/// for the requested length
/// in one live allocation until return, disjoint from the scalar and all frame allocations.
/// Callbacks must not invalidate or modify those ranges.
unsafe fn write_animation_frames_direct(
    width: u32,
    height: u32,
    frames: &[(u32, Vec<u8>)],
    truncated: bool,
    out_required: *mut usize,
    output_cb: Option<AnimationOutputCallback>,
    cancel_cb: Option<CancelCallback>,
) -> i32 {
    // SAFETY: The caller supplies an aligned, exclusively writable scalar.
    unsafe { *out_required = 0 };
    let total = match animation_frames_packet_length(width, height, frames) {
        Ok(total) => total,
        Err(AnimationPacketError::Internal) => return QL_ERROR_INTERNAL,
        Err(AnimationPacketError::LimitExceeded) => return QL_ERROR_LIMIT_EXCEEDED,
    };
    // SAFETY: The same caller-owned scalar remains exclusively writable.
    unsafe { *out_required = total };
    let Some(output_cb) = output_cb else {
        return QL_ERROR_INVALID_ARGUMENT;
    };
    let output_ptr = output_cb(total);
    if output_ptr.is_null() {
        return QL_ERROR_INTERNAL;
    }
    // SAFETY: The output callback guarantees exclusive storage for total bytes until return,
    // disjoint from frame data and out_required. The null result was rejected above.
    let output = unsafe { std::slice::from_raw_parts_mut(output_ptr, total) };
    if cancel_requested(cancel_cb) {
        return QL_ERROR_CANCELLED;
    }
    let frame_count = (frames.len() as u32 & ANIMATION_PACKET_FRAME_COUNT_MASK)
        | if truncated {
            ANIMATION_PACKET_TRUNCATED_FLAG
        } else {
            0
        };
    output[0..4].copy_from_slice(&frame_count.to_le_bytes());
    output[4..8].copy_from_slice(&width.to_le_bytes());
    output[8..12].copy_from_slice(&height.to_le_bytes());
    let mut offset = 12;
    for (delay_ms, bgra) in frames {
        if cancel_requested(cancel_cb) {
            return QL_ERROR_CANCELLED;
        }
        output[offset..offset + 4].copy_from_slice(&delay_ms.to_le_bytes());
        offset += 4;
        output[offset..offset + bgra.len()].copy_from_slice(bgra);
        offset += bgra.len();
    }
    if offset == total {
        QL_OK
    } else {
        QL_ERROR_INTERNAL
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
enum AnimationPacketError {
    Internal,
    LimitExceeded,
}

fn animation_frames_packet_length(
    width: u32,
    height: u32,
    frames: &[(u32, Vec<u8>)],
) -> std::result::Result<usize, AnimationPacketError> {
    if width == 0 || height == 0 || frames.is_empty() {
        return Err(AnimationPacketError::Internal);
    }
    let frame_bytes = usize::try_from(width)
        .map_err(|_| AnimationPacketError::LimitExceeded)?
        .checked_mul(usize::try_from(height).map_err(|_| AnimationPacketError::LimitExceeded)?)
        .and_then(|bytes| bytes.checked_mul(4))
        .ok_or(AnimationPacketError::LimitExceeded)?;
    if frames.iter().any(|(_, bgra)| bgra.len() != frame_bytes) {
        return Err(AnimationPacketError::Internal);
    }
    if frames.len() > u32::MAX as usize {
        return Err(AnimationPacketError::LimitExceeded);
    }
    let frame_packet_bytes = 4usize
        .checked_add(frame_bytes)
        .ok_or(AnimationPacketError::LimitExceeded)?;
    let total = frames
        .len()
        .checked_mul(frame_packet_bytes)
        .and_then(|bytes| 12usize.checked_add(bytes))
        .ok_or(AnimationPacketError::LimitExceeded)?;
    if total > MAX_ANIMATED_FRAME_BYTES + 12 {
        return Err(AnimationPacketError::LimitExceeded);
    }
    Ok(total)
}

fn write_animation_frames_packet(
    width: u32,
    height: u32,
    frames: &[(u32, Vec<u8>)],
    truncated: bool,
    output: &mut [u8],
) -> std::result::Result<(), AnimationPacketError> {
    let total = animation_frames_packet_length(width, height, frames)?;
    if output.len() != total {
        return Err(AnimationPacketError::Internal);
    }

    let frame_count = (frames.len() as u32 & ANIMATION_PACKET_FRAME_COUNT_MASK)
        | if truncated {
            ANIMATION_PACKET_TRUNCATED_FLAG
        } else {
            0
        };
    output[0..4].copy_from_slice(&frame_count.to_le_bytes());
    output[4..8].copy_from_slice(&width.to_le_bytes());
    output[8..12].copy_from_slice(&height.to_le_bytes());
    let mut offset = 12;
    for (delay_ms, bgra) in frames {
        output[offset..offset + 4].copy_from_slice(&delay_ms.to_le_bytes());
        offset += 4;
        output[offset..offset + bgra.len()].copy_from_slice(bgra);
        offset += bgra.len();
    }
    if offset != total {
        return Err(AnimationPacketError::Internal);
    }
    Ok(())
}

fn decode_animation_frames_bgra(
    frames: impl IntoIterator<Item = image::ImageResult<image::Frame>>,
    target_width: u32,
    target_height: u32,
    cancel_cb: Option<CancelCallback>,
) -> Option<DecodedAnimationBgra> {
    if cancel_requested(cancel_cb) {
        return None;
    }
    let mut frames = frames.into_iter();
    let first = frames.next()?.ok()?;
    let original_width = first.buffer().width();
    let original_height = first.buffer().height();
    if should_skip_native_image_decode(original_width, original_height)
        || u64::from(original_width) * u64::from(original_height) > MAX_ANIMATED_SOURCE_PIXELS
    {
        return None;
    }

    let target_width = if target_width > 0 {
        target_width
    } else {
        MAX_ANIMATED_FRAME_DIMENSION
    };
    let target_height = if target_height > 0 {
        target_height
    } else {
        MAX_ANIMATED_FRAME_DIMENSION
    };
    let target_width = target_width.clamp(1, MAX_ANIMATED_FRAME_DIMENSION);
    let target_height = target_height.clamp(1, MAX_ANIMATED_FRAME_DIMENSION);
    let scale = if original_width > target_width || original_height > target_height {
        (target_width as f64 / original_width as f64)
            .min(target_height as f64 / original_height as f64)
    } else {
        1.0
    };
    let width = ((original_width as f64 * scale).round() as u32).max(1);
    let height = ((original_height as f64 * scale).round() as u32).max(1);
    let frame_bytes = (width as usize)
        .checked_mul(height as usize)?
        .checked_mul(4)?;
    let max_frames_by_bytes = (MAX_ANIMATED_FRAME_BYTES / (frame_bytes + 4)).max(1);
    let max_frames = MAX_ANIMATED_FRAMES.min(max_frames_by_bytes);

    let mut decoded = Vec::new();
    let mut iterator = std::iter::once(Ok(first)).chain(frames);
    for frame in iterator.by_ref().take(max_frames) {
        let frame = frame.ok()?;
        if cancel_requested(cancel_cb) {
            return None;
        }
        let (num, den) = frame.delay().numer_denom_ms();
        let delay_ms = num.checked_div(den).unwrap_or(100).clamp(20, 1_000);
        let rgba = frame.into_buffer();
        let raster = if width == original_width && height == original_height {
            image::DynamicImage::ImageRgba8(rgba)
        } else {
            image::DynamicImage::ImageRgba8(rgba).resize_exact(
                width,
                height,
                image::imageops::FilterType::Triangle,
            )
        };
        let rgba = raster.to_rgba8();
        let mut bgra = Vec::with_capacity(frame_bytes);
        for (index, px) in rgba.chunks_exact(4).enumerate() {
            if index % 65_536 == 0 && cancel_requested(cancel_cb) {
                return None;
            }
            let r = px[0] as u32;
            let g = px[1] as u32;
            let b = px[2] as u32;
            let a = px[3] as u32;
            bgra.push(((b * a + 127) / 255) as u8);
            bgra.push(((g * a + 127) / 255) as u8);
            bgra.push(((r * a + 127) / 255) as u8);
            bgra.push(a as u8);
        }
        decoded.push((delay_ms, bgra));
    }
    if cancel_requested(cancel_cb) {
        return None;
    }
    let truncated = if decoded.len() >= max_frames {
        match iterator.next() {
            Some(frame) => {
                frame.ok()?;
                true
            }
            None => false,
        }
    } else {
        false
    };
    if cancel_requested(cancel_cb) {
        return None;
    }
    Some((width, height, decoded, truncated))
}

#[derive(Default)]
struct JpegMetadata {
    dimensions: Option<(u32, u32)>,
    orientation: Option<u16>,
    icc_profile: Option<Vec<u8>>,
}

#[cfg(test)]
fn jpeg_icc_profile_from_bytes(bytes: &[u8]) -> std::result::Result<Option<Vec<u8>>, ()> {
    Ok(jpeg_metadata_from_reader(std::io::Cursor::new(bytes))?.icc_profile)
}

fn jpeg_metadata_from_reader(mut reader: impl Read) -> std::result::Result<JpegMetadata, ()> {
    const MAX_JPEG_HEADER_BYTES: usize = 8 * 1024 * 1024;
    let mut signature = [0u8; 2];
    if reader.read_exact(&mut signature).is_err() || signature != [0xFF, 0xD8] {
        return Ok(JpegMetadata::default());
    }
    let mut scanned = 2usize;
    let mut chunks: Vec<(u8, Vec<u8>)> = Vec::new();
    let mut expected_count = 0u8;
    let mut metadata = JpegMetadata::default();
    loop {
        let mut marker_byte = [0u8; 1];
        reader.read_exact(&mut marker_byte).map_err(|_| ())?;
        scanned += 1;
        if marker_byte[0] != 0xFF {
            return Ok(metadata);
        }
        while marker_byte[0] == 0xFF {
            reader.read_exact(&mut marker_byte).map_err(|_| ())?;
            scanned += 1;
        }
        let marker = marker_byte[0];
        if marker == 0xDA || marker == 0xD9 {
            break;
        }
        if marker == 0x01 || (0xD0..=0xD7).contains(&marker) {
            continue;
        }
        let mut length_bytes = [0u8; 2];
        reader.read_exact(&mut length_bytes).map_err(|_| ())?;
        let len = u16::from_be_bytes(length_bytes) as usize;
        if len < 2 {
            return Err(());
        }
        let payload_len = len - 2;
        scanned = scanned.checked_add(2 + payload_len).ok_or(())?;
        if scanned > MAX_JPEG_HEADER_BYTES {
            return Err(());
        }
        let mut segment = vec![0u8; payload_len];
        reader.read_exact(&mut segment).map_err(|_| ())?;
        if is_jpeg_sof_marker(marker) && segment.len() >= 5 {
            let height = u16::from_be_bytes([segment[1], segment[2]]) as u32;
            let width = u16::from_be_bytes([segment[3], segment[4]]) as u32;
            if width > 0 && height > 0 {
                metadata.dimensions = Some((width, height));
            }
        } else if marker == 0xE1 && segment.starts_with(b"Exif\0\0") {
            metadata.orientation = tiff_orientation(&segment[6..]);
        } else if marker == 0xE2 && segment.len() > 14 && segment.starts_with(b"ICC_PROFILE\0") {
            let sequence = segment[12];
            let count = segment[13];
            if sequence == 0 || count == 0 || sequence > count || count > 16 {
                return Err(());
            }
            expected_count = expected_count.max(count);
            chunks.push((sequence, segment[14..].to_vec()));
        }
    }
    if expected_count == 0 || chunks.len() != expected_count as usize {
        return Ok(metadata);
    }
    chunks.sort_by_key(|(sequence, _)| *sequence);
    for (index, (sequence, _)) in chunks.iter().enumerate() {
        if *sequence as usize != index + 1 {
            return Err(());
        }
    }
    let total = chunks.iter().map(|(_, chunk)| chunk.len()).sum::<usize>();
    if total == 0 || total > 4 * 1024 * 1024 {
        return Err(());
    }
    let mut profile = Vec::with_capacity(total);
    for (_, chunk) in chunks {
        profile.extend_from_slice(&chunk);
    }
    metadata.icc_profile = Some(profile);
    Ok(metadata)
}

fn is_jpeg_sof_marker(marker: u8) -> bool {
    matches!(marker, 0xC0..=0xC3 | 0xC5..=0xC7 | 0xC9..=0xCB | 0xCD..=0xCF)
}

fn apply_icc_to_srgb_rgba(rgba: &mut [u8], profile: &[u8]) -> bool {
    if rgba.is_empty() || !rgba.len().is_multiple_of(4) || profile.len() > 4 * 1024 * 1024 {
        return false;
    }
    let Some(input) = qcms::Profile::new_from_slice(profile, false) else {
        return false;
    };
    if input.is_sRGB() {
        return true;
    }
    let output = qcms::Profile::new_sRGB();
    let Some(transform) = qcms::Transform::new_to(
        &input,
        &output,
        qcms::DataType::RGBA8,
        qcms::DataType::RGBA8,
        qcms::Intent::Perceptual,
    ) else {
        return false;
    };
    transform.apply(rgba);
    true
}

fn apply_gif_disposal(
    canvas: &mut [u8],
    disposal: gif::DisposalMethod,
    rect: (u16, u16, u16, u16),
    previous_canvas: Option<Vec<u8>>,
    canvas_width: u32,
) {
    match disposal {
        gif::DisposalMethod::Background => {
            let (left, top, width, height) = rect;
            let canvas_stride = canvas_width as usize * 4;
            for y in top as usize..(top as usize + height as usize) {
                for x in left as usize..(left as usize + width as usize) {
                    let offset = y * canvas_stride + x * 4;
                    if offset + 4 <= canvas.len() {
                        canvas[offset..offset + 4].fill(0);
                    }
                }
            }
        }
        gif::DisposalMethod::Previous => {
            if let Some(previous_canvas) = previous_canvas {
                if previous_canvas.len() == canvas.len() {
                    canvas.copy_from_slice(&previous_canvas);
                }
            }
        }
        _ => {}
    }
}

#[derive(Clone, Copy)]
struct RasterRect {
    left: u32,
    top: u32,
    width: u32,
    height: u32,
}

fn composite_rgba_over_at(
    canvas: &mut [u8],
    frame: &[u8],
    canvas_width: u32,
    canvas_height: u32,
    rect: RasterRect,
) {
    let copy_width = rect.width.min(canvas_width.saturating_sub(rect.left)) as usize;
    let copy_height = rect.height.min(canvas_height.saturating_sub(rect.top)) as usize;
    let canvas_stride = canvas_width as usize * 4;
    let frame_stride = rect.width as usize * 4;
    for y in 0..copy_height {
        for x in 0..copy_width {
            let src = y * frame_stride + x * 4;
            let dst = (rect.top as usize + y) * canvas_stride + (rect.left as usize + x) * 4;
            let a = frame[src + 3] as u32;
            if a == 0 {
                continue;
            }
            if a == 255 {
                canvas[dst..dst + 4].copy_from_slice(&frame[src..src + 4]);
                continue;
            }
            let inv_a = 255 - a;
            for channel in 0..3 {
                let blended =
                    (frame[src + channel] as u32 * a + canvas[dst + channel] as u32 * inv_a + 127)
                        / 255;
                canvas[dst + channel] = blended as u8;
            }
            canvas[dst + 3] = (a + canvas[dst + 3] as u32 * inv_a / 255).min(255) as u8;
        }
    }
}

fn apply_exif_orientation(image: image::DynamicImage, orientation: u16) -> image::DynamicImage {
    match orientation {
        2 => image.fliph(),
        3 => image.rotate180(),
        4 => image.flipv(),
        5 => image.fliph().rotate90(),
        6 => image.rotate90(),
        7 => image.fliph().rotate270(),
        8 => image.rotate270(),
        _ => image,
    }
}

fn tiff_orientation(tiff: &[u8]) -> Option<u16> {
    let endian = match tiff.get(0..2)? {
        b"II" => 0,
        b"MM" => 1,
        _ => return None,
    };
    if read_u16(tiff, 2, endian)? != 42 {
        return None;
    }
    let ifd = read_u32(tiff, 4, endian)? as usize;
    let count = read_u16(tiff, ifd, endian)? as usize;
    for index in 0..count {
        let entry = ifd + 2 + index * 12;
        if entry + 12 > tiff.len() {
            return None;
        }
        if read_u16(tiff, entry, endian)? == 0x0112 {
            let field_type = read_u16(tiff, entry + 2, endian)?;
            let value_count = read_u32(tiff, entry + 4, endian)?;
            if field_type == 3 && value_count == 1 {
                return read_u16(tiff, entry + 8, endian);
            }
        }
    }
    None
}

fn read_u16(bytes: &[u8], offset: usize, endian: u8) -> Option<u16> {
    let raw = [*bytes.get(offset)?, *bytes.get(offset + 1)?];
    Some(if endian == 0 {
        u16::from_le_bytes(raw)
    } else {
        u16::from_be_bytes(raw)
    })
}

fn read_u32(bytes: &[u8], offset: usize, endian: u8) -> Option<u32> {
    let raw = [
        *bytes.get(offset)?,
        *bytes.get(offset + 1)?,
        *bytes.get(offset + 2)?,
        *bytes.get(offset + 3)?,
    ];
    Some(if endian == 0 {
        u32::from_le_bytes(raw)
    } else {
        u32::from_be_bytes(raw)
    })
}

fn elapsed_ms_u32(start: Instant) -> u32 {
    start.elapsed().as_millis().min(u32::MAX as u128) as u32
}

fn should_skip_native_image_decode(width: u32, height: u32) -> bool {
    width == 0
        || height == 0
        || (width as u64).saturating_mul(height as u64) > MAX_NATIVE_IMAGE_DECODE_PIXELS
}

fn cancel_requested(cancel_cb: Option<CancelCallback>) -> bool {
    cancel_cb.map(|cb| cb()).unwrap_or(false)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;
    use std::sync::atomic::{AtomicUsize, Ordering};
    use std::time::{SystemTime, UNIX_EPOCH};

    extern "C" fn always_cancel() -> bool {
        true
    }

    static IMAGE_DECODER_CANCEL_POLLS: AtomicUsize = AtomicUsize::new(0);

    extern "C" fn cancel_after_decoder_read() -> bool {
        IMAGE_DECODER_CANCEL_POLLS.fetch_add(1, Ordering::SeqCst) >= 2
    }

    #[test]
    fn delayed_switch_requires_current_visible_generation() {
        assert!(accepts_switch_event(7, 7, true));
        assert!(!accepts_switch_event(6, 7, true));
        assert!(!accepts_switch_event(7, 7, false));
    }

    #[test]
    fn selection_worker_drops_requests_canceled_by_close_but_keeps_open_after_show() {
        assert!(accepts_selection_request(4, 4, "OPEN", false));
        assert!(accepts_selection_request(4, 4, "OPEN", true));
        assert!(!accepts_selection_request(3, 4, "OPEN", false));
        assert!(accepts_selection_request(4, 4, "SWITCH", true));
        assert!(!accepts_selection_request(4, 4, "SWITCH", false));
    }

    #[test]
    #[ignore = "requires an interactive Windows Explorer desktop"]
    fn desktop_selection_can_query_the_real_shell_view() -> Result<()> {
        let apartment = win32::com::StaApartment::initialize()?;
        let _cache_scope = ShellWindowsCacheScope {
            _apartment: &apartment,
        };
        // SAFETY: Both calls only inspect the borrowed HWND of the active desktop shell.
        let desktop = unsafe { GetShellWindow() };
        assert!(matches!(
            // SAFETY: The HWND is read synchronously and is not retained.
            unsafe { shell_view_kind(desktop) },
            Some(ShellViewKind::Desktop)
        ));
        // SAFETY: COM interfaces are acquired and used on the initialized STA.
        let _selection = unsafe { get_shell_selection(desktop) }?;
        Ok(())
    }

    #[test]
    fn selection_line_marks_the_first_file_and_what_the_paths_cover() {
        let selection = |first, coverage| {
            ShellSelection {
                paths: vec![r"C:\a.png".to_owned(), r"C:\b.pdf".to_owned()],
                first,
                coverage,
            }
            .fields()
        };
        assert_eq!(selection(0, Coverage::Exact), "C:\\a.png\tC:\\b.pdf");
        for (coverage, mark) in [
            (Coverage::Exact, ""),
            (Coverage::Partial, "\t<partial>"),
            (Coverage::SameName, "\t<same-name>"),
            (Coverage::OneOf, "\t<one-of>"),
        ] {
            assert_eq!(
                selection(1, coverage),
                format!("C:\\a.png\tC:\\b.pdf\t<first=1>{mark}")
            );
        }
    }

    /// Hosts its own folder view in a window that is never shown, so no Explorer window is touched.
    #[test]
    #[ignore = "requires a desktop that can host a Shell folder view"]
    fn selection_keeps_the_view_order_and_marks_the_focused_file() -> Result<()> {
        let _apartment = win32::com::StaApartment::initialize()?;
        let root = std::env::temp_dir().join(format!("ql-selection-{}", std::process::id()));
        std::fs::create_dir_all(&root).unwrap();
        for index in 0..600 {
            std::fs::write(root.join(format!("{index:03}.txt")), b"x").unwrap();
        }
        let wide: Vec<u16> = root.to_str().unwrap().encode_utf16().chain([0]).collect();
        // SAFETY: Every interface and the hidden host window stay on this initialized STA.
        let result = unsafe {
            (|| -> Result<(ShellSelection, ShellSelection, ShellSelection)> {
                let host = CreateWindowExW(
                    WINDOW_EX_STYLE(0),
                    w!("STATIC"),
                    PCWSTR::null(),
                    WINDOW_STYLE(0),
                    0,
                    0,
                    800,
                    600,
                    None,
                    None,
                    None,
                    None,
                )?;
                let browser: IExplorerBrowser =
                    CoCreateInstance(&ExplorerBrowser, None, CLSCTX_INPROC_SERVER)?;
                let area = RECT {
                    right: 800,
                    bottom: 600,
                    ..Default::default()
                };
                browser.Initialize(host, &area, None)?;
                let item: IShellItem =
                    SHCreateItemFromParsingName(PCWSTR(wide.as_ptr()), None::<&IBindCtx>)?;
                browser.BrowseToObject(&item, 0)?;
                let deadline = Instant::now() + Duration::from_secs(10);
                let view = loop {
                    let mut message = MSG::default();
                    while PeekMessageW(&mut message, None, 0, 0, PM_REMOVE).as_bool() {
                        DispatchMessageW(&message);
                    }
                    if let Ok(view) = browser.GetCurrentView::<IFolderView>() {
                        if view.ItemCount(SVGIO_ALLVIEW).unwrap_or(0) == 600 {
                            break view;
                        }
                    }
                    assert!(Instant::now() < deadline, "the folder view did not fill");
                    std::thread::sleep(Duration::from_millis(5));
                };
                let shell_view: IShellView = view.cast()?;
                let select = |indexes: &[i32]| -> Result<()> {
                    for (place, index) in indexes.iter().enumerate() {
                        let mut flags = SVSI_SELECT.0;
                        if place == 0 {
                            flags |= SVSI_DESELECTOTHERS.0;
                        }
                        if place == indexes.len() - 1 {
                            flags |= SVSI_FOCUSED.0;
                        }
                        view.SelectItem(*index, flags as u32)?;
                    }
                    Ok(())
                };
                select(&[5])?;
                let single = read_view_selection(&shell_view)?;
                select(&[9, 2, 4, 5])?;
                let several = read_view_selection(&shell_view)?;
                select(&(0..600).collect::<Vec<_>>())?;
                let started = Instant::now();
                let all = read_view_selection(&shell_view)?;
                println!("600 selected files: {:?}", started.elapsed());
                browser.Destroy()?;
                DestroyWindow(host)?;
                Ok((single, several, all))
            })()
        };
        std::fs::remove_dir_all(&root).unwrap();
        let (single, several, all) = result?;
        let names = |selection: &ShellSelection| -> Vec<String> {
            selection
                .paths
                .iter()
                .map(|path| {
                    Path::new(path)
                        .file_stem()
                        .unwrap()
                        .to_str()
                        .unwrap()
                        .to_owned()
                })
                .collect()
        };
        assert_eq!((names(&single), single.first), (vec!["005".to_owned()], 0));
        assert_eq!(names(&several), ["002", "004", "005", "009"]);
        assert_eq!((several.first, several.coverage), (2, Coverage::Exact));
        assert_eq!(
            (all.paths.len(), all.first, all.coverage),
            (512, 0, Coverage::Partial)
        );
        Ok(())
    }

    #[test]
    fn shell_neighbor_filter_parses_bounded_extensions() {
        assert_eq!(parse_extension_filter(""), Some(Vec::new()));
        assert_eq!(
            parse_extension_filter(".PNG;.jpg;"),
            Some(vec![".png".to_owned(), ".jpg".to_owned()])
        );
        for invalid in ["png", ".", ".p/g", ".averyveryverylongext", ".png;..\\x"] {
            assert_eq!(parse_extension_filter(invalid), None, "{invalid}");
        }
    }

    #[test]
    fn shell_neighbor_filter_matches_extensions_and_skips_folders() {
        let images = [".png".to_owned(), ".jpg".to_owned()];
        assert!(neighbor_matches_filter(r"C:\missing\a.PNG", &images));
        assert!(!neighbor_matches_filter(r"C:\missing\a.txt", &images));
        assert!(!neighbor_matches_filter(r"C:\missing\noext", &images));
        assert!(neighbor_matches_filter(r"C:\missing\folder", &[]));
        let dir = std::env::temp_dir().join(format!("ql-neighbor-{}.png", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        assert!(!neighbor_matches_filter(dir.to_str().unwrap(), &images));
        std::fs::remove_dir(&dir).unwrap();
    }

    #[test]
    fn shell_neighbor_indices_wrap_once_in_both_directions() {
        assert_eq!(neighbor_indices(1, 1, 4).collect::<Vec<_>>(), [2, 3, 0]);
        assert_eq!(neighbor_indices(1, -1, 4).collect::<Vec<_>>(), [0, 3, 2]);
        assert_eq!(neighbor_indices(0, 1, 1).count(), 0);
        assert_eq!(neighbor_indices(0, 1, 0).count(), 0);
    }

    #[test]
    fn shell_neighbor_rejects_unusable_requests_without_waiting() {
        let path = br"C:\a.png";
        let mut out = [0u8; 64];
        // SAFETY: Inputs and output are live local buffers with matching lengths.
        let mut call = |frame, preview, delta, filter: &[u8]| unsafe {
            ql_shell_neighbor(
                frame,
                2,
                preview,
                path.as_ptr(),
                path.len(),
                delta,
                filter.as_ptr(),
                filter.len(),
                out.as_mut_ptr(),
                out.len(),
            )
        };
        let started = Instant::now();
        assert!(call(0, 3, 1, b"") < 0);
        assert!(call(1, 3, 0, b"") < 0);
        // A hidden preview never touches the Shell, whatever the filter.
        assert!(call(1, 3, 1, b".png") < 0);
        // Neither does a lookup without a preview window.
        assert!(call(1, 0, 1, b".png") < 0);
        assert!(started.elapsed() < SHELL_NEIGHBOR_TIMEOUT);
    }

    #[test]
    #[ignore = "requires open Explorer windows"]
    fn explorer_item_indexes_follow_view_order() -> Result<()> {
        let apartment = win32::com::StaApartment::initialize()?;
        let _cache_scope = ShellWindowsCacheScope {
            _apartment: &apartment,
        };
        // SAFETY: Probe-only COM calls on the initialized STA.
        unsafe {
            let shell_windows = cached_shell_windows()?;
            for i in 0..shell_windows.Count()? {
                let Ok(disp) = shell_windows.Item(&VARIANT::from(i)) else {
                    continue;
                };
                let Ok(provider) = disp.cast::<IServiceProvider>() else {
                    continue;
                };
                let Ok(view) = query_shell_view(&provider) else {
                    continue;
                };
                let folder_view: IFolderView = view.cast()?;
                let folder: IShellFolder = folder_view.GetFolder()?;
                let n = folder_view.ItemCount(SVGIO_ALLVIEW)?;
                let ordered: IShellItemArray =
                    folder_view.Items(_SVGIO(SVGIO_ALLVIEW.0 | SVGIO_FLAG_VIEWORDER.0))?;
                // find_shell_neighbor walks Item(index); it must match the visible order.
                for idx in 0..n.min(300) {
                    let pidl = PidlGuard(folder_view.Item(idx)?);
                    let by_index: IShellItem = SHCreateItemWithParent(None, &folder, pidl.0)?;
                    let a = PwstrGuard(by_index.GetDisplayName(SIGDN_PARENTRELATIVEPARSING)?);
                    let b = PwstrGuard(
                        ordered
                            .GetItemAt(idx as u32)?
                            .GetDisplayName(SIGDN_PARENTRELATIVEPARSING)?,
                    );
                    assert_eq!(
                        a.0.to_string().ok(),
                        b.0.to_string().ok(),
                        "view {i} index {idx}"
                    );
                }
            }
        }
        Ok(())
    }

    #[test]
    #[ignore = "requires a desktop or Explorer window with a focused file"]
    fn peeking_at_neighbors_leaves_the_explorer_selection_alone() -> Result<()> {
        let apartment = win32::com::StaApartment::initialize()?;
        let _cache_scope = ShellWindowsCacheScope {
            _apartment: &apartment,
        };
        let was_visible = PREVIEW_VISIBLE.swap(true, Ordering::SeqCst);
        let mut answered = 0;
        // SAFETY: Read-only COM calls on the initialized STA.
        unsafe {
            let shell_windows = cached_shell_windows()?;
            let mut frames = vec![GetShellWindow()];
            for i in 0..shell_windows.Count()? {
                if let Ok(disp) = shell_windows.Item(&VARIANT::from(i)) {
                    frames.push(HWND(disp.cast::<IWebBrowser2>()?.HWND()?.0 as *mut _));
                }
            }
            for (i, frame) in frames.into_iter().enumerate() {
                let Some((view, hwnd)) = find_shell_view(frame)? else {
                    continue;
                };
                let folder_view: IFolderView = view.cast()?;
                let folder: IShellFolder = folder_view.GetFolder()?;
                let state = || -> (Option<i32>, Option<i32>) {
                    (
                        folder_view.GetFocusedItem().ok(),
                        folder_view.ItemCount(SVGIO_SELECTION).ok(),
                    )
                };
                let before = state();
                let Some(path) = before
                    .0
                    .and_then(|index| shell_item_path(&folder_view, &folder, index))
                else {
                    continue;
                };
                let peek = |path: &str, step| {
                    let (reply, _answer) = mpsc::sync_channel(1);
                    let started = Instant::now();
                    let result = find_shell_neighbor(&NeighborRequest {
                        frame: frame.0 as isize,
                        view: hwnd.0 as isize,
                        preview: 0,
                        cancel_generation: SELECTION_CANCEL_GENERATION.load(Ordering::SeqCst),
                        path: path.to_owned(),
                        step,
                        extensions: Vec::new(),
                        deadline: started + SHELL_NEIGHBOR_PEEK_TIMEOUT,
                        reply,
                    });
                    println!("window {i} step {step}: {:?}", started.elapsed());
                    result
                };
                for step in [1, -1] {
                    match peek(&path, step)? {
                        ShellNeighbor::Found(neighbor) => {
                            assert_eq!(neighbor.paths.len(), 1);
                            assert!(!neighbor.paths[0].eq_ignore_ascii_case(&path));
                            answered += 1;
                        }
                        ShellNeighbor::None => answered += 1,
                        ShellNeighbor::Unavailable => {}
                    }
                }
                // Anything but the focused item gets no answer instead of moving the focus to it.
                assert_eq!(
                    peek(r"C:\missing\elsewhere.png", 1)?,
                    ShellNeighbor::Unavailable
                );
                assert_eq!(state(), before, "window {i}");
            }
        }
        PREVIEW_VISIBLE.store(was_visible, Ordering::SeqCst);
        assert!(answered > 0, "no Shell view had a focused file");
        Ok(())
    }

    #[test]
    fn shell_child_resolution_rejects_same_name_in_another_folder() -> Result<()> {
        let _apartment = win32::com::StaApartment::initialize()?;
        let folder_path = env!("CARGO_MANIFEST_DIR");
        let folder_name: Vec<u16> = folder_path.encode_utf16().chain([0]).collect();
        // SAFETY: The folder path is NUL terminated and the Shell item stays on this STA.
        let item: IShellItem = unsafe {
            SHCreateItemFromParsingName(PCWSTR(folder_name.as_ptr()), None::<&IBindCtx>)
        }?;
        // SAFETY: The existing folder item and static handler ID stay alive for the binding.
        let folder: IShellFolder =
            unsafe { item.BindToHandler(None::<&IBindCtx>, &BHID_SFObject) }?;
        let target = Path::new(folder_path).join("Cargo.toml");
        let other = Path::new(folder_path).join("other").join("Cargo.toml");
        // SAFETY: Both lookups use the same owned Shell folder and run on its originating STA.
        unsafe {
            assert!(resolve_shell_child(&folder, target.to_str().unwrap())?.is_some());
            assert!(resolve_shell_child(&folder, other.to_str().unwrap())?.is_none());
        }
        Ok(())
    }

    #[test]
    fn esc_close_is_owned_only_by_explorer_with_a_visible_preview() {
        // Shell owns focus over plain content: Esc closes.
        assert!(esc_close_should_fire(true, true, false));
        // Shell owns focus with an Explorer rename/search box focused: suppressed.
        assert!(!esc_close_should_fire(true, true, true));
        // WinUI (or another app) owns focus: native never emits a competing close, even when
        // the XAML search box looks like plain content to the Win32 focus query.
        assert!(!esc_close_should_fire(false, true, false));
        assert!(!esc_close_should_fire(false, true, true));
        // Neither owner: never fires.
        assert!(!esc_close_should_fire(false, false, false));
        assert!(!esc_close_should_fire(false, false, true));
        assert!(!esc_close_should_fire(true, false, false));
        assert!(!esc_close_should_fire(true, false, true));
    }

    #[test]
    fn animation_exports_honor_cancellation_before_file_access() {
        let path = b"missing.gif";
        let mut output = [0u8; 16];

        assert_eq!(
            // SAFETY: Immutable path and exclusive output arrays stay live and disjoint until return.
            unsafe {
                ql_decode_gif_frames_sized_cancelable(
                    path.as_ptr(),
                    path.len(),
                    0,
                    0,
                    output.as_mut_ptr(),
                    output.len(),
                    Some(always_cancel),
                )
            },
            -3
        );
        assert_eq!(
            // SAFETY: Immutable path and exclusive output arrays stay live and disjoint until return.
            unsafe {
                ql_decode_webp_frames_sized_cancelable(
                    path.as_ptr(),
                    path.len(),
                    0,
                    0,
                    output.as_mut_ptr(),
                    output.len(),
                    Some(always_cancel),
                )
            },
            -3
        );
    }

    #[test]
    fn ffi_accepts_multibyte_windows_path_sized_strings() {
        let value = "界".repeat(12_000);
        assert!(value.len() > 32 * 1024);
        assert_eq!(
            // SAFETY: The fixture buffer is live, or these invalid arguments are rejected before access.
            unsafe { utf8_arg(value.as_ptr(), value.len(), MAX_FFI_STRING_BYTES) },
            Some(value.as_str())
        );
    }

    #[test]
    fn native_image_decode_skips_extreme_pixel_counts() {
        assert!(!should_skip_native_image_decode(8_000, 6_000));
        assert!(should_skip_native_image_decode(8_001, 6_000));
        assert!(should_skip_native_image_decode(0, 6_000));
    }

    #[test]
    fn static_raster_target_keeps_fit_boxes_and_lets_long_images_use_the_pixel_budget() {
        // Window-sized boxes and the default box keep their previous fit-inside results.
        assert_eq!(
            native_image_target_dimensions(6000, 4000, 1074, 738),
            (1074, 716)
        );
        assert_eq!(
            native_image_target_dimensions(4000, 3000, 0, 0),
            (2048, 1536)
        );
        assert_eq!(native_image_target_dimensions(800, 600, 0, 0), (800, 600));
        // A tall screenshot fits a large box up to the long-edge cap.
        assert_eq!(
            native_image_target_dimensions(
                1080,
                20_000,
                MAX_IMAGE_RASTER_EDGE,
                MAX_IMAGE_RASTER_EDGE
            ),
            (442, 8192)
        );
        // Rounding both edges up would cross the pixel budget; the result is floored instead.
        assert_eq!(
            native_image_target_dimensions(
                1080,
                6000,
                MAX_IMAGE_RASTER_EDGE,
                MAX_IMAGE_RASTER_EDGE
            ),
            (868, 4827)
        );
        for (width, height) in [
            (1, 100_000),
            (100_000, 1),
            (9000, 9000),
            (2049, 2049),
            (50_000, 3),
        ] {
            let (w, h) =
                native_image_target_dimensions(width, height, MAX_IMAGE_RASTER_EDGE, u32::MAX);
            assert!(
                raster_dimensions_within_budget(w, h),
                "{width}x{height} -> {w}x{h}"
            );
        }
    }

    #[test]
    fn static_raster_dimensions_allow_one_long_edge_within_the_square_budget() {
        assert!(raster_dimensions_within_budget(2048, 2048));
        assert!(raster_dimensions_within_budget(512, 8192));
        assert!(!raster_dimensions_within_budget(513, 8192));
        assert!(!raster_dimensions_within_budget(1, 8193));
        assert!(!raster_dimensions_within_budget(0, 1));
    }

    #[test]
    fn native_image_decode_peak_budget_accepts_48mp_rgba32f_without_orientation() {
        let input = NativeImageDecodeBudgetInput {
            source_width: 8_000,
            source_height: 6_000,
            decoded_bytes: 48_000_000 * 16,
            decoded_bytes_per_pixel: 16,
            target_width: MAX_IMAGE_RASTER_DIMENSION,
            target_height: MAX_IMAGE_RASTER_DIMENSION,
            orientation: None,
            include_waveform: false,
        };
        let peak = checked_native_image_decode_peak_bytes(input).expect("checked 48 MP peak");

        assert_eq!(peak, 843_497_472);
        assert!(peak <= MAX_NATIVE_IMAGE_DECODE_PEAK_BYTES);
        assert!(native_image_decode_fits_peak_budget(input));
    }

    #[test]
    fn native_image_decode_peak_budget_rejects_three_source_orientation_peak() {
        let input = NativeImageDecodeBudgetInput {
            source_width: 8_000,
            source_height: 6_000,
            decoded_bytes: 48_000_000 * 16,
            decoded_bytes_per_pixel: 16,
            target_width: MAX_IMAGE_RASTER_DIMENSION,
            target_height: MAX_IMAGE_RASTER_DIMENSION,
            orientation: Some(5),
            include_waveform: false,
        };
        let peak = checked_native_image_decode_peak_bytes(input).expect("checked orientation peak");

        assert_eq!(peak, 2_304_000_000);
        assert!(peak > MAX_NATIVE_IMAGE_DECODE_PEAK_BYTES);
        assert!(!native_image_decode_fits_peak_budget(input));
    }

    #[test]
    fn native_image_decode_peak_budget_rejects_checked_arithmetic_overflow() {
        assert!(
            checked_native_image_decode_peak_bytes(NativeImageDecodeBudgetInput {
                source_width: u32::MAX,
                source_height: u32::MAX,
                decoded_bytes: u64::MAX,
                decoded_bytes_per_pixel: 16,
                target_width: MAX_IMAGE_RASTER_DIMENSION,
                target_height: MAX_IMAGE_RASTER_DIMENSION,
                orientation: None,
                include_waveform: true,
            })
            .is_none()
        );
    }

    #[test]
    fn native_image_packet_length_checks_plain_waveform_and_overflow() {
        assert_eq!(
            checked_native_image_packet_length(2, 1, false),
            Some(IMAGE_PACKET_HEADER_BYTES + 8)
        );
        assert_eq!(
            checked_native_image_packet_length(2, 1, true),
            Some(IMAGE_WAVEFORM_PACKET_HEADER_BYTES + 8 + IMAGE_WAVEFORM_DENSITY_BYTES)
        );
        assert_eq!(
            checked_native_image_packet_length(usize::MAX, 2, false),
            None
        );
    }

    #[test]
    fn animation_packet_distinguishes_internal_layout_from_output_limit() {
        let bad_frame = vec![(20, vec![0u8; 3])];
        let mut output = [0u8; 32];
        let mut required = usize::MAX;
        assert_eq!(
            // SAFETY: Frame storage, aligned scalar and exclusive output array are live/disjoint.
            unsafe {
                write_animation_frames_v2(
                    1,
                    1,
                    &bad_frame,
                    false,
                    output.as_mut_ptr(),
                    output.len(),
                    &mut required,
                )
            },
            QL_ERROR_INTERNAL
        );
        assert_eq!(required, 0);

        let overflowing_dimensions = vec![(20, Vec::new())];
        assert_eq!(
            animation_frames_packet_length(u32::MAX, u32::MAX, &overflowing_dimensions,),
            Err(AnimationPacketError::LimitExceeded)
        );
    }

    #[test]
    fn animation_packet_marks_truncation_without_changing_layout() {
        let frames = vec![(20, vec![1, 2, 3, 4])];
        let mut output = vec![0u8; 20];
        write_animation_frames_packet(1, 1, &frames, true, &mut output)
            .expect("write truncated packet");
        let raw_count = u32::from_le_bytes(output[..4].try_into().unwrap());
        assert_eq!(raw_count & ANIMATION_PACKET_FRAME_COUNT_MASK, 1);
        assert_ne!(raw_count & ANIMATION_PACKET_TRUNCATED_FLAG, 0);
        assert_eq!(output.len(), 12 + 4 + 4);
    }

    fn tiny_animation_frame() -> image::Frame {
        image::Frame::new(image::RgbaImage::from_pixel(
            1,
            1,
            image::Rgba([1, 2, 3, 255]),
        ))
    }

    #[test]
    fn animation_lookahead_distinguishes_complete_and_truncated_frame_limits() {
        for count in [
            MAX_ANIMATED_FRAMES - 1,
            MAX_ANIMATED_FRAMES,
            MAX_ANIMATED_FRAMES + 1,
        ] {
            let frames = (0..count).map(|_| Ok(tiny_animation_frame()));
            let (_, _, decoded, truncated) =
                decode_animation_frames_bgra(frames, 1, 1, None).expect("decode frames");
            assert_eq!(decoded.len(), count.min(MAX_ANIMATED_FRAMES));
            assert_eq!(truncated, count > MAX_ANIMATED_FRAMES);
        }
    }

    #[test]
    fn animation_lookahead_rejects_decoder_error_after_frame_limit() {
        let frames = (0..MAX_ANIMATED_FRAMES).map(|_| Ok(tiny_animation_frame()));
        let error = image::ImageError::IoError(std::io::Error::new(
            std::io::ErrorKind::UnexpectedEof,
            "injected lookahead failure",
        ));
        assert!(decode_animation_frames_bgra(
            frames.chain(std::iter::once(Err(error))),
            1,
            1,
            None,
        )
        .is_none());
    }

    #[test]
    fn animation_lookahead_honors_cancellation_after_iterator_advances() {
        static CANCELED: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
        extern "C" fn is_canceled() -> bool {
            CANCELED.load(Ordering::SeqCst)
        }

        for has_extra_frame in [false, true] {
            CANCELED.store(false, Ordering::SeqCst);
            let mut count = 0;
            let frames = std::iter::from_fn(|| {
                count += 1;
                if count > MAX_ANIMATED_FRAMES {
                    CANCELED.store(true, Ordering::SeqCst);
                    return has_extra_frame.then(|| Ok(tiny_animation_frame()));
                }
                Some(Ok(tiny_animation_frame()))
            });
            assert!(decode_animation_frames_bgra(frames, 1, 1, Some(is_canceled)).is_none());
        }
    }

    #[test]
    fn native_png_decode_preserves_alpha_premultiply() {
        let path = temp_image_path("png");
        let pixels = [255u8, 0, 0, 128, 0, 255, 0, 255];
        image::save_buffer(&path, &pixels, 2, 1, image::ColorType::Rgba8).expect("write png");

        let decoded = decode_image_bgra(path.to_str().unwrap(), 0, 0, None).expect("decode png");
        let _ = std::fs::remove_file(path);

        assert_eq!(decoded.0, 2);
        assert_eq!(decoded.1, 1);
        assert_eq!(decoded.7, vec![0, 0, 128, 128, 0, 255, 0, 255]);
    }

    #[test]
    fn native_bmp_decode_honors_target_size() {
        let path = temp_image_path("bmp");
        let pixels = vec![64u8; 4 * 4 * 3];
        image::save_buffer(&path, &pixels, 4, 4, image::ColorType::Rgb8).expect("write bmp");

        let decoded = decode_image_bgra(path.to_str().unwrap(), 2, 2, None).expect("decode bmp");
        let _ = std::fs::remove_file(path);

        assert_eq!(decoded.0, 2);
        assert_eq!(decoded.1, 2);
        assert_eq!(decoded.2, 4);
        assert_eq!(decoded.3, 4);
        assert_eq!(decoded.7.len(), 2 * 2 * 4);
    }

    #[test]
    fn native_svg_loads_system_fonts_only_when_converting_text() {
        let font_cache = OnceLock::new();
        let options = super::svg_options(&font_cache, None);
        let geometry = br#"<svg xmlns="http://www.w3.org/2000/svg" width="40" height="20"><rect width="40" height="20" /></svg>"#;
        let text = br#"<svg xmlns="http://www.w3.org/2000/svg" width="40" height="20"><text x="1" y="15">A</text></svg>"#;
        let tree = resvg::usvg::Tree::from_data(geometry, &options).unwrap();
        assert_eq!(tree.root().children().len(), 1);
        assert!(font_cache.get().is_none());

        let _tree = resvg::usvg::Tree::from_data(text, &options).unwrap();
        assert!(font_cache.get().is_some());
    }

    #[test]
    fn native_svg_decode_honors_target_size_and_premultiplies_alpha() {
        let path = temp_image_path("svg");
        fs::write(
            &path,
            br##"<svg xmlns="http://www.w3.org/2000/svg" width="400" height="200"><rect width="400" height="200" fill="#ff0000" fill-opacity="0.5"/></svg>"##,
        )
        .expect("write svg");

        let decoded =
            decode_image_bgra(path.to_str().unwrap(), 100, 100, None).expect("decode svg");
        let _ = fs::remove_file(path);

        assert_eq!((decoded.0, decoded.1), (100, 50));
        assert_eq!((decoded.2, decoded.3), (400, 200));
        assert_eq!(decoded.7.len(), 100 * 50 * 4);
        assert_eq!(&decoded.7[..4], &[0, 0, 128, 128]);
    }

    #[test]
    fn native_svg_decode_does_not_read_external_images() {
        let path = temp_image_path("svg");
        let external_path = path.with_extension("png");
        image::save_buffer(
            &external_path,
            &[255u8, 0, 0, 255],
            1,
            1,
            image::ColorType::Rgba8,
        )
        .expect("write external image");
        let external_name = external_path.file_name().unwrap().to_string_lossy();
        fs::write(
            &path,
            format!(
                r#"<svg xmlns="http://www.w3.org/2000/svg" width="1" height="1"><image href="{external_name}" width="1" height="1"/></svg>"#
            ),
        )
        .expect("write svg");

        let decoded = decode_image_bgra(path.to_str().unwrap(), 1, 1, None).expect("decode svg");
        let _ = fs::remove_file(path);
        let _ = fs::remove_file(external_path);

        assert_eq!(decoded.7, vec![0, 0, 0, 0]);
    }

    #[test]
    fn native_svg_decode_does_not_read_data_uri_images() {
        // This is a tiny nested SVG encoded as a data URI.  Keeping the payload inline makes the
        // test independent of the filesystem and exercises the separate `resolve_data` hook.
        let svg = br##"<svg xmlns="http://www.w3.org/2000/svg" width="1" height="1">
            <image href="data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHdpZHRoPSIxIiBoZWlnaHQ9IjEiPjxyZWN0IHdpZHRoPSIxIiBoZWlnaHQ9IjEiIGZpbGw9InJlZCIvPjwvc3ZnPg==" width="1" height="1"/>
        </svg>"##;

        let decoded = decode_svg_bgra_bytes(svg, 1, 1, None).expect("decode svg");

        assert_eq!(decoded.7, vec![0, 0, 0, 0]);
    }

    #[test]
    fn native_svg_decode_clamps_huge_filter_regions() {
        let svg = br##"<svg xmlns="http://www.w3.org/2000/svg" width="4" height="4">
            <defs>
                <filter id="huge" x="-1000000" y="-1000000" width="2000000" height="2000000">
                    <feFlood flood-color="#ff0000"/>
                </filter>
            </defs>
            <rect width="4" height="4" filter="url(#huge)"/>
        </svg>"##;

        let decoded = decode_svg_bgra_bytes(svg, 4, 4, None).expect("decode filtered svg");

        assert_eq!((decoded.0, decoded.1), (4, 4));
        assert_eq!(decoded.7.len(), 4 * 4 * 4);
    }

    #[test]
    fn native_svg_decode_clamps_default_object_bounding_box_filter_regions() {
        // With the SVG default `objectBoundingBox` units, this region used to turn into a
        // multi-terabyte intermediate allocation in the 0.47 renderer.  Keep this exact shape as
        // a regression test for the 0.48 source-pixmap intersection and filter-region clamp.
        let svg = br##"<svg xmlns="http://www.w3.org/2000/svg" width="4" height="4">
            <defs>
                <filter id="huge" x="-1000" y="-1000" width="2800" height="2600">
                    <feGaussianBlur stdDeviation="8"/>
                </filter>
            </defs>
            <g filter="url(#huge)">
                <rect x="0" y="0" width="4" height="4" fill="#2463eb"/>
            </g>
        </svg>"##;

        let decoded = decode_svg_bgra_bytes(svg, 4, 4, None).expect("decode filtered svg");

        assert_eq!((decoded.0, decoded.1), (4, 4));
        assert_eq!(decoded.7.len(), 4 * 4 * 4);
    }

    #[test]
    fn native_svg_decode_handles_non_finite_filter_arithmetic_without_unbounded_output() {
        let svg = br##"<svg xmlns="http://www.w3.org/2000/svg" width="2" height="2">
            <defs>
                <filter id="arithmetic" x="0" y="0" width="2" height="2">
                    <feComposite in="SourceGraphic" in2="SourceGraphic" operator="arithmetic" k1="1e100" k2="0" k3="0" k4="0"/>
                </filter>
            </defs>
            <rect width="2" height="2" fill="#ff0000" filter="url(#arithmetic)"/>
        </svg>"##;

        // Depending on the parser's finite-value policy, malformed arithmetic is either rejected
        // before rendering or clamped by resvg.  Both outcomes must remain fail-closed and bounded.
        if let Some(decoded) = decode_svg_bgra_bytes(svg, 2, 2, None) {
            assert_eq!((decoded.0, decoded.1), (2, 2));
            assert_eq!(decoded.7.len(), 2 * 2 * 4);
        }
    }

    #[test]
    fn native_svg_markup_budget_honors_cancellation_before_tree_parse() {
        static MARKUP_CANCEL_POLLS: AtomicUsize = AtomicUsize::new(0);

        extern "C" fn cancel_after_first_markup_chunk() -> bool {
            MARKUP_CANCEL_POLLS.fetch_add(1, Ordering::SeqCst) >= 1
        }

        let mut svg = br##"<svg xmlns="http://www.w3.org/2000/svg" width="1" height="1"><rect width="1" height="1"/></svg>"##.to_vec();
        svg.resize(128 * 1024, b' ');
        MARKUP_CANCEL_POLLS.store(0, Ordering::SeqCst);

        assert!(
            decode_svg_bgra_bytes(svg.as_slice(), 1, 1, Some(cancel_after_first_markup_chunk))
                .is_none()
        );
        assert!(MARKUP_CANCEL_POLLS.load(Ordering::SeqCst) >= 2);
    }

    #[test]
    fn native_jpeg_decode_accepts_exif_orientation_corpus() {
        let path = temp_image_path("jpg");
        let jpeg = jpeg_with_orientation_segment(6);
        std::fs::write(&path, jpeg).expect("write jpeg");

        let decoded = decode_image_bgra(path.to_str().unwrap(), 0, 0, None).expect("decode jpeg");
        let _ = std::fs::remove_file(path);

        assert_eq!(decoded.0, 2);
        assert_eq!(decoded.1, 1);
        assert_eq!(decoded.2, 1);
        assert_eq!(decoded.3, 2);
    }

    #[test]
    fn native_image_packet_preflight_honors_jpeg_orientation() {
        let mut jpeg = std::io::Cursor::new(jpeg_with_orientation_segment(6));

        assert_eq!(
            preflight_native_image_packet_length(
                &mut jpeg,
                ImageFormat::Jpeg,
                MAX_NATIVE_IMAGE_DECODE_PIXELS,
                1,
                2,
                false,
            ),
            Ok(IMAGE_PACKET_HEADER_BYTES + 4)
        );
        assert_eq!(
            preflight_native_image_packet_length(
                &mut jpeg,
                ImageFormat::Jpeg,
                MAX_NATIVE_IMAGE_DECODE_PIXELS,
                1,
                2,
                true,
            ),
            Ok(IMAGE_WAVEFORM_PACKET_HEADER_BYTES + 4 + IMAGE_WAVEFORM_DENSITY_BYTES)
        );
    }

    #[test]
    fn native_jpeg_decode_rejects_invalid_icc_profile_corpus() {
        let path = temp_image_path("jpg");
        let jpeg = jpeg_with_icc_segment();
        std::fs::write(&path, jpeg).expect("write jpeg");

        let decoded = decode_image_bgra(path.to_str().unwrap(), 0, 0, None);
        let _ = std::fs::remove_file(path);

        assert!(decoded.is_none());
    }

    #[test]
    fn jpeg_icc_profile_from_bytes_reassembles_segments() {
        let jpeg = jpeg_with_split_icc_segments();
        let profile = jpeg_icc_profile_from_bytes(&jpeg)
            .expect("parse jpeg")
            .expect("icc profile");

        assert_eq!(profile, b"quicklook-next-test-icc");
    }

    #[test]
    fn jpeg_icc_stream_stops_before_scan_data() {
        let mut jpeg = jpeg_with_split_icc_segments();
        jpeg.extend(std::iter::repeat_n(0x7f, 16 * 1024 * 1024));
        let mut reader = std::io::Cursor::new(&jpeg);

        let metadata = jpeg_metadata_from_reader(&mut reader).expect("parse jpeg");
        let profile = metadata.icc_profile.expect("icc profile");

        assert_eq!(profile, b"quicklook-next-test-icc");
        assert!(reader.position() < 1024 * 1024);
    }

    #[test]
    fn jpeg_metadata_stream_reads_dimensions_and_orientation() {
        let jpeg = jpeg_with_orientation_segment(6);
        let metadata = jpeg_metadata_from_reader(std::io::Cursor::new(jpeg)).expect("parse jpeg");

        assert_eq!(metadata.dimensions, Some((1, 2)));
        assert_eq!(metadata.orientation, Some(6));
    }

    #[test]
    fn native_jpeg_decode_accepts_adobe_transform_corpus() {
        let path = temp_image_path("jpg");
        let jpeg = jpeg_with_adobe_transform_segment();
        std::fs::write(&path, jpeg).expect("write adobe jpeg");

        let decoded =
            decode_image_bgra(path.to_str().unwrap(), 0, 0, None).expect("decode adobe jpeg");
        let _ = std::fs::remove_file(path);

        assert_eq!(decoded.0, 2);
        assert_eq!(decoded.1, 1);
        assert_eq!(decoded.7.len(), 2 * 4);
    }

    #[test]
    fn native_tiff_decode_handles_16_bit_luma_corpus() {
        let path = temp_image_path("tiff");
        let pixels = [0u8, 0, 255, 255];
        image::save_buffer(&path, &pixels, 2, 1, image::ColorType::L16).expect("write tiff");

        let decoded = decode_image_bgra(path.to_str().unwrap(), 0, 0, None).expect("decode tiff");
        let _ = std::fs::remove_file(path);

        assert_eq!(decoded.0, 2);
        assert_eq!(decoded.1, 1);
        assert_eq!(decoded.7, vec![0, 0, 0, 255, 255, 255, 255, 255]);
    }

    #[test]
    fn native_webp_decode_corpus_preserves_pixels() {
        let path = temp_image_path("webp");
        let pixels = [10u8, 20, 30, 255, 200, 210, 220, 255];
        image::save_buffer(&path, &pixels, 2, 1, image::ColorType::Rgba8).expect("write webp");

        let decoded = decode_image_bgra(path.to_str().unwrap(), 0, 0, None).expect("decode webp");
        let _ = std::fs::remove_file(path);

        assert_eq!(decoded.0, 2);
        assert_eq!(decoded.1, 1);
        assert_eq!(decoded.7, vec![30, 20, 10, 255, 220, 210, 200, 255]);
    }

    #[test]
    fn native_webp_frame_extraction_accepts_static_corpus() {
        let path = temp_image_path("webp");
        let pixels = [10u8, 20, 30, 255, 200, 210, 220, 255];
        image::save_buffer(&path, &pixels, 2, 1, image::ColorType::Rgba8).expect("write webp");

        let decoded = decode_webp_frames_bgra(path.to_str().unwrap(), 0, 0, None)
            .expect("decode webp frames");
        let _ = std::fs::remove_file(path);

        assert_eq!(decoded.0, 2);
        assert_eq!(decoded.1, 1);
        assert_eq!(decoded.2.len(), 1);
        assert_eq!(decoded.2[0].1, vec![30, 20, 10, 255, 220, 210, 200, 255]);
    }

    #[test]
    #[ignore]
    fn external_image_corpus_smoke() {
        let corpus_dir = match std::env::var("QL_IMAGE_CORPUS_DIR") {
            Ok(value) => std::path::PathBuf::from(value),
            Err(_) => return,
        };

        for file in ["jpeg-cmyk.jpg", "jpeg-wide-gamut-icc.jpg"] {
            let path = corpus_dir.join(file);
            if path.exists() {
                let decoded = decode_image_bgra(path.to_str().unwrap(), 1024, 1024, None)
                    .expect("decode external jpeg sample");
                assert_eq!(
                    jpeg_external_golden(file),
                    Some((decoded.0, decoded.1, decoded.7.len(), fnv1a64(&decoded.7)))
                );
            }
        }
        for file in ["gif-disposal-background.gif", "gif-disposal-previous.gif"] {
            let path = corpus_dir.join(file);
            if path.exists() {
                let frames = decode_gif_frames_bgra(path.to_str().unwrap(), 512, 512, None)
                    .expect("decode external gif sample");
                assert!(!frames.2.is_empty());
            }
        }
        for file in [
            "webp-animated.webp",
            "webp-animated-alpha.webp",
            "webp-animated-blend.webp",
        ] {
            let path = corpus_dir.join(file);
            if path.exists() {
                let frames = decode_webp_frames_bgra(path.to_str().unwrap(), 512, 512, None)
                    .expect("decode external webp sample");
                assert!(
                    frames.2.len() > 1,
                    "animated WebP sample should decode multiple frames: {file}"
                );
                assert_eq!(
                    webp_external_golden(file),
                    Some((
                        frames.0,
                        frames.1,
                        frames.2.len(),
                        fnv1a64(&frames.2[0].1),
                        fnv1a64(&frames.2.last().unwrap().1)
                    ))
                );

                use std::os::windows::io::AsRawHandle;
                let mut source = fs::File::open(&path).expect("open external WebP handle");
                source
                    .seek(SeekFrom::Start(1))
                    .expect("position external WebP handle");
                let position = source.stream_position().expect("WebP handle position");
                let logical_name = file.as_bytes();
                let length = source.metadata().expect("WebP metadata").len();
                let mut required = 0usize;
                assert_eq!(
                    // SAFETY: The source/name stay live; null/zero output is a size query and
                    // required is aligned exclusive scalar storage, separate from those inputs.
                    unsafe {
                        ql_decode_animation_frames_handle(
                            source.as_raw_handle() as isize,
                            length,
                            logical_name.as_ptr(),
                            logical_name.len(),
                            512,
                            512,
                            std::ptr::null_mut(),
                            0,
                            &mut required,
                            None,
                        )
                    },
                    QL_ERROR_BUFFER_TOO_SMALL
                );
                let mut packet = vec![0u8; required];
                assert_eq!(
                    // SAFETY: The source/name stay live and packet/required provide disjoint writable
                    // storage for the full synchronous decode; the export never adopts the source.
                    unsafe {
                        ql_decode_animation_frames_handle(
                            source.as_raw_handle() as isize,
                            length,
                            logical_name.as_ptr(),
                            logical_name.len(),
                            512,
                            512,
                            packet.as_mut_ptr(),
                            packet.len(),
                            &mut required,
                            None,
                        )
                    },
                    QL_OK
                );
                let raw_frame_count = u32::from_le_bytes(packet[..4].try_into().unwrap());
                assert_eq!(
                    (raw_frame_count & ANIMATION_PACKET_FRAME_COUNT_MASK) as usize,
                    frames.2.len()
                );
                assert_eq!(
                    raw_frame_count & ANIMATION_PACKET_TRUNCATED_FLAG != 0,
                    frames.3
                );
                assert_eq!(source.stream_position().unwrap(), position);
            }
        }
        for file in ["avif-still.avif", "heic-still.heic", "jxl-still.jxl"] {
            let path = corpus_dir.join(file);
            if path.exists() {
                assert!(
                    decode_image_bgra(path.to_str().unwrap(), 512, 512, None).is_none(),
                    "modern format unexpectedly gained Rust native decode: {file}"
                );
            }
        }
    }

    fn fnv1a64(bytes: &[u8]) -> u64 {
        let mut hash = 0xcbf29ce484222325u64;
        for byte in bytes {
            hash ^= u64::from(*byte);
            hash = hash.wrapping_mul(0x100000001b3);
        }
        hash
    }

    fn webp_external_golden(file: &str) -> Option<(u32, u32, usize, u64, u64)> {
        match file {
            "webp-animated.webp" => Some((483, 512, 8, 16886177616233196080, 12174948178456794470)),
            "webp-animated-alpha.webp" => {
                Some((483, 512, 8, 16886177616233196080, 12174948178456794470))
            }
            "webp-animated-blend.webp" => {
                Some((483, 512, 8, 16886177616233196080, 12174948178456794470))
            }
            _ => None,
        }
    }

    fn jpeg_external_golden(file: &str) -> Option<(u32, u32, usize, u64)> {
        match file {
            "jpeg-cmyk.jpg" => Some((200, 133, 106400, 8550377178255403641)),
            "jpeg-wide-gamut-icc.jpg" => Some((864, 576, 1990656, 3104830790765744668)),
            _ => None,
        }
    }

    #[test]
    fn native_gif_decode_uses_first_animation_frame_corpus() {
        use image::codecs::gif::{GifEncoder, Repeat};

        let path = temp_image_path("gif");
        let first = image::RgbaImage::from_raw(1, 1, vec![255, 0, 0, 255]).unwrap();
        let second = image::RgbaImage::from_raw(1, 1, vec![0, 0, 255, 255]).unwrap();
        let file = std::fs::File::create(&path).expect("create gif");
        let mut encoder = GifEncoder::new(file);
        encoder.set_repeat(Repeat::Infinite).expect("set repeat");
        encoder
            .encode_frame(image::Frame::new(first))
            .expect("write first frame");
        encoder
            .encode_frame(image::Frame::new(second))
            .expect("write second frame");
        drop(encoder);

        let decoded = decode_image_bgra(path.to_str().unwrap(), 0, 0, None).expect("decode gif");
        let _ = std::fs::remove_file(path);

        assert_eq!(decoded.0, 1);
        assert_eq!(decoded.1, 1);
        assert_eq!(decoded.7, vec![0, 0, 255, 255]);
    }

    #[test]
    fn native_gif_frame_extraction_returns_bounded_frames() {
        let path = write_two_frame_gif();

        let decoded =
            decode_gif_frames_bgra(path.to_str().unwrap(), 1, 1, None).expect("decode gif frames");
        let _ = std::fs::remove_file(path);

        assert_eq!(decoded.0, 1);
        assert_eq!(decoded.1, 1);
        assert_eq!(decoded.2.len(), 2);
        assert_eq!(decoded.2[0].1, vec![0, 0, 255, 255]);
        assert_eq!(decoded.2[1].1, vec![255, 0, 0, 255]);
    }

    #[test]
    fn native_gif_frame_extraction_marks_frames_over_limit() {
        for count in [
            MAX_ANIMATED_FRAMES - 1,
            MAX_ANIMATED_FRAMES,
            MAX_ANIMATED_FRAMES + 1,
        ] {
            let mut bytes = Vec::new();
            let mut encoder = gif::Encoder::new(&mut bytes, 1, 1, &[]).expect("gif encoder");
            encoder
                .set_repeat(gif::Repeat::Infinite)
                .expect("set repeat");
            for index in 0..count {
                let mut pixel = [
                    (index as u8).wrapping_mul(3),
                    (index as u8).wrapping_mul(5),
                    (index as u8).wrapping_mul(7),
                    255,
                ];
                let mut frame = gif::Frame::from_rgba_speed(1, 1, &mut pixel, 10);
                frame.delay = 2;
                encoder.write_frame(&frame).expect("write gif frame");
            }
            drop(encoder);

            let decoded = decode_gif_frames_bgra_reader(Cursor::new(bytes), 1, 1, None)
                .expect("decode bounded gif");
            assert_eq!(decoded.2.len(), count.min(MAX_ANIMATED_FRAMES));
            assert_eq!(decoded.3, count > MAX_ANIMATED_FRAMES);
        }
    }

    #[test]
    fn native_gif_frame_extraction_honors_background_disposal() {
        let path = write_disposal_gif(gif::DisposalMethod::Background);

        let decoded =
            decode_gif_frames_bgra(path.to_str().unwrap(), 2, 1, None).expect("decode gif frames");
        let _ = std::fs::remove_file(path);

        assert_eq!(decoded.2.len(), 3);
        assert_eq!(decoded.2[2].1, vec![0, 255, 0, 255, 0, 0, 0, 0]);
    }

    #[test]
    fn native_gif_frame_extraction_honors_previous_disposal() {
        let path = write_disposal_gif(gif::DisposalMethod::Previous);

        let decoded =
            decode_gif_frames_bgra(path.to_str().unwrap(), 2, 1, None).expect("decode gif frames");
        let _ = std::fs::remove_file(path);

        assert_eq!(decoded.2.len(), 3);
        assert_eq!(decoded.2[2].1, vec![0, 255, 0, 255, 0, 0, 255, 255]);
    }

    #[test]
    fn image_decoders_cancel_during_actual_reads_and_allow_fresh_decode() {
        static CANCELED: AtomicBool = AtomicBool::new(false);
        extern "C" fn is_canceled() -> bool {
            CANCELED.load(Ordering::SeqCst)
        }

        struct CancelOnRead<'a> {
            input: Cursor<&'a [u8]>,
            reads: &'a std::cell::Cell<usize>,
            cancel_at: usize,
        }
        impl Read for CancelOnRead<'_> {
            fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
                let length = buffer.len().min(8);
                let count = self.input.read(&mut buffer[..length])?;
                if count > 0 {
                    let reads = self.reads.get() + 1;
                    self.reads.set(reads);
                    if reads == self.cancel_at {
                        CANCELED.store(true, Ordering::SeqCst);
                    }
                }
                Ok(count)
            }
        }
        impl Seek for CancelOnRead<'_> {
            fn seek(&mut self, position: SeekFrom) -> io::Result<u64> {
                self.input.seek(position)
            }
        }

        let mut corpus = Vec::new();
        for animated in [false, true] {
            let mut bytes = Vec::new();
            {
                let mut encoder = png::Encoder::new(&mut bytes, 1, 1);
                encoder.set_color(png::ColorType::Rgba);
                encoder.set_depth(png::BitDepth::Eight);
                if animated {
                    encoder.set_animated(2, 0).expect("enable APNG");
                }
                let mut writer = encoder.write_header().expect("PNG header");
                writer
                    .write_image_data(&[255, 0, 0, 255])
                    .expect("PNG frame");
                if animated {
                    writer
                        .write_image_data(&[0, 255, 0, 255])
                        .expect("APNG frame");
                }
                writer.finish().expect("finish PNG");
            }
            corpus.push((if animated { "apng" } else { "png" }, bytes));
        }
        let mut gif = Vec::new();
        {
            let mut encoder = gif::Encoder::new(&mut gif, 1, 1, &[]).expect("GIF encoder");
            for mut pixel in [[255, 0, 0, 255], [0, 255, 0, 255]] {
                encoder
                    .write_frame(&gif::Frame::from_rgba_speed(1, 1, &mut pixel, 10))
                    .expect("GIF frame");
            }
        }
        corpus.push(("gif", gif));
        let webp = std::fs::read(
            std::path::Path::new(env!("CARGO_MANIFEST_DIR"))
                .join("../../testdata/image-corpus/external/webp-animated.webp"),
        )
        .expect("read animated WebP fixture");
        corpus.push(("webp", webp));

        for (format, bytes) in corpus {
            for cancel_at in [1, 3] {
                let reads = std::cell::Cell::new(0);
                for cancel in [true, false] {
                    CANCELED.store(false, Ordering::SeqCst);
                    reads.set(0);
                    let reader = CancelOnRead {
                        input: Cursor::new(bytes.as_slice()),
                        reads: &reads,
                        cancel_at: if cancel { cancel_at } else { usize::MAX },
                    };
                    let decoded = match format {
                        "png" => decode_image_bgra_reader(
                            reader,
                            "cancel.png",
                            1,
                            1,
                            Some(is_canceled),
                            Some(ImageFormat::Png),
                        )
                        .is_some(),
                        "apng" => {
                            decode_png_frames_bgra_reader(reader, 1, 1, Some(is_canceled)).is_some()
                        }
                        "gif" => {
                            decode_gif_frames_bgra_reader(reader, 1, 1, Some(is_canceled)).is_some()
                        }
                        "webp" => decode_webp_frames_bgra_reader(reader, 1, 1, Some(is_canceled))
                            .is_some(),
                        _ => unreachable!(),
                    };
                    assert_eq!(decoded, !cancel, "{format}: cancel at read {cancel_at}");
                    if cancel {
                        assert_eq!(reads.get(), cancel_at, "no read after cancellation");
                        assert!(CANCELED.load(Ordering::SeqCst));
                    }
                }
            }
        }
    }

    #[test]
    fn image_decoder_reads_honor_cancellation_boundaries() {
        let mut png_bytes = Cursor::new(Vec::new());
        {
            let mut encoder = png::Encoder::new(&mut png_bytes, 1, 1);
            encoder.set_color(png::ColorType::Rgba);
            encoder.set_depth(png::BitDepth::Eight);
            let mut writer = encoder.write_header().expect("write PNG header");
            writer
                .write_image_data(&[255, 0, 0, 255])
                .expect("write PNG pixels");
            writer.finish().expect("finish PNG");
        }

        IMAGE_DECODER_CANCEL_POLLS.store(0, Ordering::SeqCst);
        assert!(decode_image_bgra_reader(
            Cursor::new(png_bytes.into_inner()),
            "cancel.png",
            1,
            1,
            Some(cancel_after_decoder_read),
            Some(ImageFormat::Png),
        )
        .is_none());
        assert!(IMAGE_DECODER_CANCEL_POLLS.load(Ordering::SeqCst) >= 3);

        let mut gif_bytes = Vec::new();
        {
            let mut encoder = gif::Encoder::new(&mut gif_bytes, 1, 1, &[]).expect("create GIF");
            let mut pixels = vec![255, 0, 0, 255];
            let frame = gif::Frame::from_rgba_speed(1, 1, &mut pixels, 10);
            encoder.write_frame(&frame).expect("write GIF frame");
        }

        IMAGE_DECODER_CANCEL_POLLS.store(0, Ordering::SeqCst);
        assert!(decode_gif_frames_bgra_reader(
            Cursor::new(gif_bytes),
            1,
            1,
            Some(cancel_after_decoder_read),
        )
        .is_none());
        assert!(IMAGE_DECODER_CANCEL_POLLS.load(Ordering::SeqCst) >= 3);

        let mut apng_bytes = Cursor::new(Vec::new());
        {
            let mut encoder = png::Encoder::new(&mut apng_bytes, 1, 1);
            encoder.set_color(png::ColorType::Rgba);
            encoder.set_depth(png::BitDepth::Eight);
            encoder.set_animated(2, 0).expect("enable APNG");
            let mut writer = encoder.write_header().expect("write APNG header");
            writer.set_frame_delay(1, 10).expect("first APNG delay");
            writer
                .write_image_data(&[255, 0, 0, 255])
                .expect("write first APNG frame");
            writer.set_frame_delay(2, 10).expect("second APNG delay");
            writer
                .write_image_data(&[0, 255, 0, 255])
                .expect("write second APNG frame");
            writer.finish().expect("finish APNG");
        }

        IMAGE_DECODER_CANCEL_POLLS.store(0, Ordering::SeqCst);
        assert!(decode_png_frames_bgra_reader(
            Cursor::new(apng_bytes.into_inner()),
            1,
            1,
            Some(cancel_after_decoder_read),
        )
        .is_none());
        assert!(IMAGE_DECODER_CANCEL_POLLS.load(Ordering::SeqCst) >= 3);
    }

    fn temp_image_path(ext: &str) -> std::path::PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos();
        std::env::temp_dir().join(format!("quicklook-next-native-{nanos}.{ext}"))
    }

    fn write_two_frame_gif() -> std::path::PathBuf {
        use image::codecs::gif::{GifEncoder, Repeat};

        let path = temp_image_path("gif");
        let first = image::RgbaImage::from_raw(1, 1, vec![255, 0, 0, 255]).unwrap();
        let second = image::RgbaImage::from_raw(1, 1, vec![0, 0, 255, 255]).unwrap();
        let file = std::fs::File::create(&path).expect("create gif");
        let mut encoder = GifEncoder::new(file);
        encoder.set_repeat(Repeat::Infinite).expect("set repeat");
        encoder
            .encode_frame(image::Frame::new(first))
            .expect("write first frame");
        encoder
            .encode_frame(image::Frame::new(second))
            .expect("write second frame");
        path
    }

    fn write_disposal_gif(disposal: gif::DisposalMethod) -> std::path::PathBuf {
        let path = temp_image_path("gif");
        let file = std::fs::File::create(&path).expect("create gif");
        let mut encoder = gif::Encoder::new(file, 2, 1, &[]).expect("gif encoder");
        encoder
            .set_repeat(gif::Repeat::Infinite)
            .expect("set repeat");

        let mut first_pixels = vec![255, 0, 0, 255, 255, 0, 0, 255];
        let mut first = gif::Frame::from_rgba_speed(2, 1, &mut first_pixels, 10);
        first.delay = 10;
        first.dispose = gif::DisposalMethod::Keep;
        encoder.write_frame(&first).expect("write first frame");

        let mut second_pixels = vec![0, 0, 255, 255];
        let mut second = gif::Frame::from_rgba_speed(1, 1, &mut second_pixels, 10);
        second.left = 1;
        second.delay = 10;
        second.dispose = disposal;
        encoder.write_frame(&second).expect("write second frame");

        let mut third_pixels = vec![0, 255, 0, 255];
        let mut third = gif::Frame::from_rgba_speed(1, 1, &mut third_pixels, 10);
        third.left = 0;
        third.delay = 10;
        third.dispose = gif::DisposalMethod::Keep;
        encoder.write_frame(&third).expect("write third frame");
        path
    }

    fn jpeg_with_orientation_segment(orientation: u16) -> Vec<u8> {
        let mut jpeg = Vec::new();
        let mut encoder = image::codecs::jpeg::JpegEncoder::new(&mut jpeg);
        encoder
            .encode(
                &[255, 0, 0, 0, 0, 255],
                1,
                2,
                image::ExtendedColorType::Rgb8,
            )
            .expect("encode jpeg");
        drop(encoder);

        let mut tiff = Vec::new();
        tiff.extend_from_slice(b"II");
        tiff.extend_from_slice(&42u16.to_le_bytes());
        tiff.extend_from_slice(&8u32.to_le_bytes());
        tiff.extend_from_slice(&1u16.to_le_bytes());
        tiff.extend_from_slice(&0x0112u16.to_le_bytes());
        tiff.extend_from_slice(&3u16.to_le_bytes());
        tiff.extend_from_slice(&1u32.to_le_bytes());
        tiff.extend_from_slice(&orientation.to_le_bytes());
        tiff.extend_from_slice(&0u16.to_le_bytes());
        tiff.extend_from_slice(&0u32.to_le_bytes());

        let mut app1 = Vec::new();
        app1.extend_from_slice(b"Exif\0\0");
        app1.extend_from_slice(&tiff);
        let len = (app1.len() + 2) as u16;

        let mut output = Vec::with_capacity(jpeg.len() + app1.len() + 4);
        output.extend_from_slice(&jpeg[..2]);
        output.extend_from_slice(&[0xFF, 0xE1]);
        output.extend_from_slice(&len.to_be_bytes());
        output.extend_from_slice(&app1);
        output.extend_from_slice(&jpeg[2..]);
        output
    }

    fn jpeg_with_icc_segment() -> Vec<u8> {
        jpeg_with_icc_chunks(&[b"quicklook-next-test-icc".as_slice()])
    }

    #[test]
    fn native_apng_frame_extraction_returns_composited_frames() {
        let path = std::env::temp_dir().join(format!(
            "quicklook-next-animation-{}.png",
            std::process::id()
        ));
        let file = std::fs::File::create(&path).expect("create APNG");
        let mut encoder = png::Encoder::new(file, 2, 1);
        encoder.set_color(png::ColorType::Rgba);
        encoder.set_depth(png::BitDepth::Eight);
        encoder.set_animated(2, 0).expect("enable APNG");
        let mut writer = encoder.write_header().expect("write APNG header");
        writer.set_frame_delay(1, 10).expect("first delay");
        writer
            .write_image_data(&[255, 0, 0, 255, 255, 0, 0, 255])
            .expect("first frame");
        writer.set_frame_delay(2, 10).expect("second delay");
        writer
            .write_image_data(&[0, 255, 0, 255, 0, 255, 0, 255])
            .expect("second frame");
        writer.finish().expect("finish APNG");

        let (width, height, frames, truncated) =
            decode_png_frames_bgra(path.to_str().unwrap(), 2, 1, None).expect("decode APNG");
        let _ = std::fs::remove_file(path);

        assert_eq!((width, height, frames.len(), truncated), (2, 1, 2, false));
        assert_eq!(frames[0].0, 100);
        assert_eq!(frames[1].0, 200);
        assert_eq!(&frames[0].1[..4], &[0, 0, 255, 255]);
        assert_eq!(&frames[1].1[..4], &[0, 255, 0, 255]);
    }

    fn jpeg_with_split_icc_segments() -> Vec<u8> {
        jpeg_with_icc_chunks(&[b"quicklook-next-".as_slice(), b"test-icc".as_slice()])
    }

    fn jpeg_with_icc_chunks(chunks: &[&[u8]]) -> Vec<u8> {
        let mut jpeg = Vec::new();
        let mut encoder = image::codecs::jpeg::JpegEncoder::new(&mut jpeg);
        encoder
            .encode(
                &[255, 0, 0, 0, 255, 0],
                2,
                1,
                image::ExtendedColorType::Rgb8,
            )
            .expect("encode jpeg");
        drop(encoder);

        let mut output = Vec::new();
        output.extend_from_slice(&jpeg[..2]);
        for (index, chunk) in chunks.iter().enumerate() {
            let mut app2 = Vec::new();
            app2.extend_from_slice(b"ICC_PROFILE\0");
            app2.push((index + 1) as u8);
            app2.push(chunks.len() as u8);
            app2.extend_from_slice(chunk);
            let len = (app2.len() + 2) as u16;
            output.extend_from_slice(&[0xFF, 0xE2]);
            output.extend_from_slice(&len.to_be_bytes());
            output.extend_from_slice(&app2);
        }
        output.extend_from_slice(&jpeg[2..]);
        output
    }

    fn jpeg_with_adobe_transform_segment() -> Vec<u8> {
        let mut jpeg = Vec::new();
        let mut encoder = image::codecs::jpeg::JpegEncoder::new(&mut jpeg);
        encoder
            .encode(
                &[255, 255, 0, 0, 255, 255],
                2,
                1,
                image::ExtendedColorType::Rgb8,
            )
            .expect("encode jpeg");
        drop(encoder);

        let mut app14 = Vec::new();
        app14.extend_from_slice(b"Adobe");
        app14.extend_from_slice(&100u16.to_be_bytes());
        app14.extend_from_slice(&0u16.to_be_bytes());
        app14.extend_from_slice(&0u16.to_be_bytes());
        app14.push(1);
        let len = (app14.len() + 2) as u16;

        let mut output = Vec::with_capacity(jpeg.len() + app14.len() + 4);
        output.extend_from_slice(&jpeg[..2]);
        output.extend_from_slice(&[0xFF, 0xEE]);
        output.extend_from_slice(&len.to_be_bytes());
        output.extend_from_slice(&app14);
        output.extend_from_slice(&jpeg[2..]);
        output
    }
}

#[cfg(test)]
mod handle_v2_tests {
    use super::*;
    use std::io::{Cursor, Seek, SeekFrom, Write};
    use std::os::windows::io::AsRawHandle;
    use std::path::PathBuf;
    use std::sync::atomic::{AtomicU64, Ordering};
    use std::time::{SystemTime, UNIX_EPOCH};

    // SystemTime's observable precision can be lower than nanoseconds on Windows. The
    // counter keeps parallel tests from writing to the same temporary input file.
    static HANDLE_TEST_FILE_SEQUENCE: AtomicU64 = AtomicU64::new(0);

    fn create_input(extension: &str, bytes: &[u8]) -> (PathBuf, fs::File) {
        let path = std::env::temp_dir().join(format!(
            "quicklook-next-handle-v2-{}-{}-{}.{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos(),
            HANDLE_TEST_FILE_SEQUENCE.fetch_add(1, Ordering::Relaxed),
            extension
        ));
        fs::write(&path, bytes).expect("write handle input");
        let file = fs::File::open(&path).expect("open handle input");
        (path, file)
    }

    fn create_output(extension: &str, bytes: &[u8]) -> (PathBuf, fs::File) {
        let path = std::env::temp_dir().join(format!(
            "quicklook-next-handle-v2-output-{}-{}-{}.{}",
            std::process::id(),
            SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .unwrap()
                .as_nanos(),
            HANDLE_TEST_FILE_SEQUENCE.fetch_add(1, Ordering::Relaxed),
            extension
        ));
        let mut file = fs::OpenOptions::new()
            .read(true)
            .write(true)
            .create_new(true)
            .open(&path)
            .expect("create handle output");
        file.write_all(bytes).expect("initialize handle output");
        file.flush().expect("flush handle output");
        file.seek(SeekFrom::Start(0))
            .expect("position handle output");
        (path, file)
    }

    extern "C" fn always_cancel() -> bool {
        true
    }

    static IMAGE_METADATA_CANCEL_POLLS: AtomicUsize = AtomicUsize::new(0);
    static STATIC_IMAGE_PREFLIGHT_CANCEL_POLLS: AtomicUsize = AtomicUsize::new(0);

    extern "C" fn cancel_image_metadata_during_read() -> bool {
        IMAGE_METADATA_CANCEL_POLLS.fetch_add(1, Ordering::SeqCst) >= 4
    }

    extern "C" fn cancel_static_image_after_preflight() -> bool {
        STATIC_IMAGE_PREFLIGHT_CANCEL_POLLS.fetch_add(1, Ordering::SeqCst) >= 2
    }

    static ARCHIVE_OUTPUT_CANCEL_POLLS: AtomicUsize = AtomicUsize::new(0);

    extern "C" fn cancel_archive_output_after_validation() -> bool {
        ARCHIVE_OUTPUT_CANCEL_POLLS.fetch_add(1, Ordering::SeqCst) >= 2
    }

    #[allow(clippy::too_many_arguments)]
    fn call_text_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_preview_text_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    fn call_probe_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_probe_file_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                out_buf,
                out_cap,
                out_required,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_executable_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_preview_executable_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_torrent_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_preview_torrent_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_mail_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_preview_mail_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_archive_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_preview_archive_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_package_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_preview_package_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_image_metadata_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_preview_image_metadata_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_office_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_preview_office_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    /// One window of Office pages through the exported call, sized by a first empty one.
    fn office_pages(
        file: &fs::File,
        logical_name: &str,
        open_pages: u64,
        first_page: u32,
        page_count: u32,
    ) -> std::result::Result<serde_json::Value, i32> {
        let mut output = Vec::new();
        loop {
            let mut required = 0usize;
            // SAFETY: The file, name and output live across the call and do not overlap.
            let status = unsafe {
                ql_preview_office_pages_handle(
                    file.as_raw_handle() as isize,
                    file.metadata().unwrap().len(),
                    logical_name.as_ptr(),
                    logical_name.len(),
                    open_pages,
                    first_page,
                    page_count,
                    output.as_mut_ptr(),
                    output.len(),
                    &mut required,
                    None,
                )
            };
            match status {
                QL_OK => return Ok(serde_json::from_slice(&output[..required]).expect("JSON")),
                QL_ERROR_BUFFER_TOO_SMALL => output.resize(required, 0),
                error => return Err(error),
            }
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_office_image_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_extract_office_image_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_office_layout_image_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        image_ref_utf8: *const u8,
        image_ref_len: usize,
        target_width: u32,
        target_height: u32,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_extract_office_layout_image_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                image_ref_utf8,
                image_ref_len,
                target_width,
                target_height,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_package_icon_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_extract_package_icon_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_image_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        target_width: u32,
        target_height: u32,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_decode_image_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                target_width,
                target_height,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_image_with_waveform_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        target_width: u32,
        target_height: u32,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_decode_image_with_waveform_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                target_width,
                target_height,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_gif_frames_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        target_width: u32,
        target_height: u32,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_decode_gif_frames_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                target_width,
                target_height,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_animation_frames_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        target_width: u32,
        target_height: u32,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_decode_animation_frames_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                target_width,
                target_height,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_ebook_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_preview_ebook_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_archive_entry_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        entry_path_utf8: *const u8,
        entry_path_len: usize,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_extract_archive_entry_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                entry_path_utf8,
                entry_path_len,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    #[allow(clippy::too_many_arguments)]
    fn call_archive_entry_output_handle(
        source_handle: isize,
        expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        entry_path_utf8: *const u8,
        entry_path_len: usize,
        output_handle: isize,
        output_capacity: u64,
        out_written: *mut u64,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_extract_archive_entry_to_output_handle(
                source_handle,
                expected_length,
                logical_name_utf8,
                logical_name_len,
                entry_path_utf8,
                entry_path_len,
                output_handle,
                output_capacity,
                out_written,
                cancel_cb,
            )
        }
    }

    fn zip_bytes(entries: &[(&str, &[u8])]) -> Vec<u8> {
        let mut writer = zip::ZipWriter::new(Cursor::new(Vec::new()));
        for (name, bytes) in entries {
            writer
                .start_file(*name, zip::write::SimpleFileOptions::default())
                .expect("start ZIP entry");
            writer.write_all(bytes).expect("write ZIP entry");
        }
        writer.finish().expect("finish ZIP").into_inner()
    }

    fn valid_epub_bytes() -> Vec<u8> {
        zip_bytes(&[
            (
                "META-INF/container.xml",
                br#"<container><rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles></container>"#,
            ),
            (
                "OEBPS/content.opf",
                br#"<package><metadata><dc:title>Handle Book</dc:title><dc:creator>Rust</dc:creator></metadata><manifest><item id="c1" href="chapter.xhtml" media-type="application/xhtml+xml"/></manifest><spine><itemref idref="c1"/></spine></package>"#,
            ),
            (
                "OEBPS/chapter.xhtml",
                br#"<html><body><h1>Handle Chapter</h1><p>Reader content.</p></body></html>"#,
            ),
        ])
    }

    #[allow(clippy::too_many_arguments)]
    fn call_sqlite_handles(
        main_handle: isize,
        main_expected_length: u64,
        wal_handle: isize,
        wal_expected_length: u64,
        shm_handle: isize,
        shm_expected_length: u64,
        logical_name_utf8: *const u8,
        logical_name_len: usize,
        out_buf: *mut u8,
        out_cap: usize,
        out_required: *mut usize,
        cancel_cb: Option<CancelCallback>,
    ) -> i32 {
        // SAFETY: Test callers keep HANDLEs/input ranges live and provide disjoint aligned
        // scalar/output storage; malformed null/length cases return before accessing them.
        unsafe {
            ql_preview_sqlite_handles(
                main_handle,
                main_expected_length,
                wal_handle,
                wal_expected_length,
                shm_handle,
                shm_expected_length,
                logical_name_utf8,
                logical_name_len,
                out_buf,
                out_cap,
                out_required,
                cancel_cb,
            )
        }
    }

    type SafeHandleCall =
        fn(isize, u64, *const u8, usize, *mut u8, usize, *mut usize, Option<CancelCallback>) -> i32;

    fn preview_json_with(
        call: SafeHandleCall,
        file: &fs::File,
        logical_name: &str,
    ) -> serde_json::Value {
        let logical_name = logical_name.as_bytes();
        let mut required = 0usize;
        let status = call(
            file.as_raw_handle() as isize,
            file.metadata().unwrap().len(),
            logical_name.as_ptr(),
            logical_name.len(),
            std::ptr::null_mut(),
            0,
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_BUFFER_TOO_SMALL);
        assert!(required > 0);

        let mut output = vec![0u8; required];
        let status = call(
            file.as_raw_handle() as isize,
            file.metadata().unwrap().len(),
            logical_name.as_ptr(),
            logical_name.len(),
            output.as_mut_ptr(),
            output.len(),
            &mut required,
            None,
        );
        assert_eq!(status, QL_OK);
        serde_json::from_slice(&output[..required]).expect("handle preview JSON")
    }

    fn preview_json(file: &fs::File, logical_name: &str) -> serde_json::Value {
        preview_json_with(call_text_handle, file, logical_name)
    }

    #[test]
    fn text_handle_preview_obeys_buffer_contract_without_moving_caller_position() {
        let (path, mut file) = create_input("md", b"# Handle preview\n\nRust input");
        file.seek(SeekFrom::Start(5))
            .expect("position caller handle");
        let original_position = file.stream_position().expect("read caller position");
        let logical_name = b"README.md";
        let expected_length = file.metadata().unwrap().len();

        let mut required = usize::MAX;
        let status = call_text_handle(
            file.as_raw_handle() as isize,
            expected_length,
            logical_name.as_ptr(),
            logical_name.len(),
            std::ptr::null_mut(),
            0,
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_BUFFER_TOO_SMALL);
        assert!(required > 8);
        assert_eq!(file.stream_position().unwrap(), original_position);

        let mut small = [0u8; 8];
        let status = call_text_handle(
            file.as_raw_handle() as isize,
            expected_length,
            logical_name.as_ptr(),
            logical_name.len(),
            small.as_mut_ptr(),
            small.len(),
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_BUFFER_TOO_SMALL);
        assert!(required > small.len());
        assert_eq!(file.stream_position().unwrap(), original_position);

        let exact_length = required;
        let mut exact = vec![0u8; exact_length];
        let status = call_text_handle(
            file.as_raw_handle() as isize,
            expected_length,
            logical_name.as_ptr(),
            logical_name.len(),
            exact.as_mut_ptr(),
            exact.len(),
            &mut required,
            None,
        );
        assert_eq!(status, QL_OK);
        assert_eq!(required, exact_length);
        let json: serde_json::Value =
            serde_json::from_slice(&exact).expect("exact handle preview JSON");
        assert_eq!(json["kind"], "markdown");
        assert_eq!(json["title"], "README.md");
        let rendered = json.to_string();
        assert!(rendered.contains("Handle preview"));
        assert!(rendered.contains("Rust input"));
        assert_eq!(file.stream_position().unwrap(), original_position);

        let mut oversized = vec![0u8; exact_length + 32];
        let status = call_text_handle(
            file.as_raw_handle() as isize,
            expected_length,
            logical_name.as_ptr(),
            logical_name.len(),
            oversized.as_mut_ptr(),
            oversized.len(),
            &mut required,
            None,
        );
        assert_eq!(status, QL_OK);
        assert_eq!(required, exact_length);
        assert_eq!(file.stream_position().unwrap(), original_position);

        let status = call_text_handle(
            file.as_raw_handle() as isize,
            expected_length,
            logical_name.as_ptr(),
            logical_name.len(),
            oversized.as_mut_ptr(),
            oversized.len(),
            std::ptr::null_mut(),
            None,
        );
        assert_eq!(status, QL_ERROR_INVALID_ARGUMENT);
        let status = call_text_handle(
            file.as_raw_handle() as isize,
            expected_length,
            logical_name.as_ptr(),
            logical_name.len(),
            std::ptr::null_mut(),
            1,
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_INVALID_ARGUMENT);
        assert_eq!(
            file.stream_position().expect("caller position after FFI"),
            original_position
        );

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn image_metadata_handle_obeys_buffer_contract_without_moving_caller_position() {
        let bytes = b"GIF89a\x02\x00\x03\x00\x00\x00\x00\x3B";
        let (path, mut file) = create_input("bin", bytes);
        file.seek(SeekFrom::Start(7))
            .expect("position caller image handle");
        let position = file.stream_position().unwrap();
        let expected_length = file.metadata().unwrap().len();
        let logical_name = b"pinned-image.gif";
        let mut required = usize::MAX;

        assert_eq!(
            call_image_metadata_handle(
                file.as_raw_handle() as isize,
                expected_length,
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        assert!(required > 8);
        assert_eq!(file.stream_position().unwrap(), position);

        let mut small = [0xA5u8; 8];
        assert_eq!(
            call_image_metadata_handle(
                file.as_raw_handle() as isize,
                expected_length,
                logical_name.as_ptr(),
                logical_name.len(),
                small.as_mut_ptr(),
                small.len(),
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        assert!(required > small.len());
        assert_eq!(small, [0xA5; 8]);
        assert_eq!(file.stream_position().unwrap(), position);

        let exact_length = required;
        let mut output = vec![0u8; exact_length];
        assert_eq!(
            call_image_metadata_handle(
                file.as_raw_handle() as isize,
                expected_length,
                logical_name.as_ptr(),
                logical_name.len(),
                output.as_mut_ptr(),
                output.len(),
                &mut required,
                None,
            ),
            QL_OK
        );
        assert_eq!(required, exact_length);
        let metadata: serde_json::Value =
            serde_json::from_slice(&output).expect("image metadata JSON");
        assert_eq!(metadata["format"], "GIF");
        assert_eq!(metadata["width"], 2);
        assert_eq!(metadata["height"], 3);
        assert_eq!(metadata["animated"], false);
        assert_eq!(file.stream_position().unwrap(), position);

        assert_eq!(
            call_image_metadata_handle(
                file.as_raw_handle() as isize,
                expected_length,
                logical_name.as_ptr(),
                logical_name.len(),
                output.as_mut_ptr(),
                output.len(),
                std::ptr::null_mut(),
                None,
            ),
            QL_ERROR_INVALID_ARGUMENT
        );
        required = usize::MAX;
        assert_eq!(
            call_image_metadata_handle(
                file.as_raw_handle() as isize,
                expected_length,
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                1,
                &mut required,
                None,
            ),
            QL_ERROR_INVALID_ARGUMENT
        );
        assert_eq!(required, 0);
        assert_eq!(file.stream_position().unwrap(), position);

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn image_metadata_handle_rejects_invalid_non_disk_wrong_length_and_logical_name() {
        let bytes = b"GIF89a\x01\x00\x01\x00\x00\x00\x00\x3B";
        let (path, file) = create_input("gif", bytes);
        let logical_name = b"image.gif";
        let mut required = usize::MAX;

        assert_eq!(
            call_image_metadata_handle(
                0,
                0,
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_INVALID_HANDLE
        );
        assert_eq!(required, 0);

        let non_disk = fs::OpenOptions::new()
            .read(true)
            .open("NUL")
            .expect("open non-disk NUL device");
        required = usize::MAX;
        assert_eq!(
            call_image_metadata_handle(
                non_disk.as_raw_handle() as isize,
                0,
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_INVALID_HANDLE
        );
        assert_eq!(required, 0);

        required = usize::MAX;
        assert_eq!(
            call_image_metadata_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len() + 1,
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_LENGTH_MISMATCH
        );
        assert_eq!(required, 0);

        required = usize::MAX;
        assert_eq!(
            call_image_metadata_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                MAX_LOGICAL_NAME_BYTES + 1,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_INVALID_ARGUMENT
        );
        assert_eq!(required, 0);

        drop(non_disk);
        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn image_metadata_handle_honors_cancellation_without_moving_caller_position() {
        let bytes = b"GIF89a\x01\x00\x01\x00\x00\x00\x00\x3B";
        let (path, mut file) = create_input("gif", bytes);
        file.seek(SeekFrom::Start(4))
            .expect("position cancelled image handle");
        let position = file.stream_position().unwrap();
        let logical_name = b"cancelled.gif";
        let mut required = usize::MAX;
        IMAGE_METADATA_CANCEL_POLLS.store(0, Ordering::SeqCst);

        assert_eq!(
            call_image_metadata_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
                Some(cancel_image_metadata_during_read),
            ),
            QL_ERROR_CANCELLED
        );
        assert_eq!(required, 0);
        assert_eq!(file.stream_position().unwrap(), position);

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn handle_probe_obeys_buffer_contract_without_moving_caller_position() {
        let (path, mut file) = create_input("svg", br#"<svg xmlns="http://www.w3.org/2000/svg"/>"#);
        file.seek(SeekFrom::Start(7))
            .expect("position caller handle");
        let position = file.stream_position().unwrap();
        let logical_name = b"renamed.svg";
        let length = file.metadata().unwrap().len();
        let mut required = 0;

        let status = call_probe_handle(
            file.as_raw_handle() as isize,
            length,
            logical_name.as_ptr(),
            logical_name.len(),
            std::ptr::null_mut(),
            0,
            &mut required,
        );
        assert_eq!(status, QL_ERROR_BUFFER_TOO_SMALL);
        assert!(required > 0);
        assert_eq!(file.stream_position().unwrap(), position);

        let mut output = vec![0; required];
        let status = call_probe_handle(
            file.as_raw_handle() as isize,
            length,
            logical_name.as_ptr(),
            logical_name.len(),
            output.as_mut_ptr(),
            output.len(),
            &mut required,
        );
        assert_eq!(status, QL_OK);
        let probe: serde_json::Value = serde_json::from_slice(&output).expect("handle probe JSON");
        assert_eq!(probe["path"], "renamed.svg");
        assert_eq!(probe["extension"], ".svg");
        assert_eq!(probe["kind"], "image");
        assert_eq!(probe["size"], length);
        assert_eq!(file.stream_position().unwrap(), position);

        assert_eq!(
            call_probe_handle(
                file.as_raw_handle() as isize,
                length + 1,
                logical_name.as_ptr(),
                logical_name.len(),
                output.as_mut_ptr(),
                output.len(),
                &mut required,
            ),
            QL_ERROR_LENGTH_MISMATCH
        );
        assert_eq!(file.stream_position().unwrap(), position);
        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn path_and_handle_probes_share_apng_animation_metadata() {
        let mut apng = Vec::new();
        {
            let mut encoder = png::Encoder::new(&mut apng, 2, 1);
            encoder.set_color(png::ColorType::Rgba);
            encoder.set_depth(png::BitDepth::Eight);
            encoder.set_animated(2, 0).expect("enable APNG");
            let mut writer = encoder.write_header().expect("write APNG header");
            writer.set_frame_delay(1, 10).expect("first APNG delay");
            writer
                .write_image_data(&[255, 0, 0, 255, 255, 0, 0, 255])
                .expect("first APNG frame");
            writer.set_frame_delay(2, 10).expect("second APNG delay");
            writer
                .write_image_data(&[0, 255, 0, 255, 0, 255, 0, 255])
                .expect("second APNG frame");
            writer.finish().expect("finish APNG");
        }

        let (path, mut file) = create_input("png", &apng);
        let path_probe: serde_json::Value = serde_json::from_str(
            &preview::file_probe::probe_path_json(path.to_str().unwrap()).expect("path probe"),
        )
        .expect("path probe JSON");
        assert_eq!(path_probe["isAnimated"], true);

        file.seek(SeekFrom::Start(5))
            .expect("position caller APNG handle");
        let position = file.stream_position().unwrap();
        let logical_name = b"renamed.png";
        let length = file.metadata().unwrap().len();
        let mut required = 0usize;
        assert_eq!(
            call_probe_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        let mut output = vec![0u8; required];
        assert_eq!(
            call_probe_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                output.as_mut_ptr(),
                output.len(),
                &mut required,
            ),
            QL_OK
        );
        let handle_probe: serde_json::Value =
            serde_json::from_slice(&output).expect("HANDLE APNG probe JSON");
        assert_eq!(handle_probe["isAnimated"], path_probe["isAnimated"]);
        assert_eq!(file.stream_position().unwrap(), position);

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn text_handle_preview_rejects_invalid_non_disk_and_wrong_length_handles() {
        let logical_name = b"sample.txt";
        let mut output = [0u8; 128];
        let mut required = usize::MAX;
        let status = call_text_handle(
            0,
            0,
            logical_name.as_ptr(),
            logical_name.len(),
            output.as_mut_ptr(),
            output.len(),
            &mut required,
            Some(always_cancel),
        );
        assert_eq!(status, QL_ERROR_CANCELLED);
        assert_eq!(required, 0);

        let status = call_text_handle(
            0,
            0,
            logical_name.as_ptr(),
            logical_name.len(),
            output.as_mut_ptr(),
            output.len(),
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_INVALID_HANDLE);
        assert_eq!(required, 0);

        // SAFETY: This returns a borrowed pseudo-handle; validation rejects it as a non-file.
        let thread = unsafe { windows::Win32::System::Threading::GetCurrentThread() };
        let status = call_text_handle(
            thread.0 as isize,
            0,
            logical_name.as_ptr(),
            logical_name.len(),
            output.as_mut_ptr(),
            output.len(),
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_INVALID_HANDLE);

        let (path, file) = create_input("txt", b"length check");
        let status = call_text_handle(
            file.as_raw_handle() as isize,
            file.metadata().unwrap().len() + 1,
            logical_name.as_ptr(),
            logical_name.len(),
            output.as_mut_ptr(),
            output.len(),
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_LENGTH_MISMATCH);
        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn package_handles_use_logical_name_and_preserve_caller_position_and_contract() {
        let mut png = Cursor::new(Vec::new());
        image::DynamicImage::ImageRgba8(image::ImageBuffer::from_pixel(
            24,
            20,
            image::Rgba([30, 120, 220, 255]),
        ))
        .write_to(&mut png, image::ImageFormat::Png)
        .expect("encode package icon");
        let icon = png.into_inner();
        let package = zip_bytes(&[
            (
                "AppxManifest.xml",
                br#"<Package><Identity Name="Handle.Package" Version="1.2.3.4" Publisher="CN=Rust"/><Applications><Application Executable="handle.exe"><uap:VisualElements DisplayName="Handle Package" Square150x150Logo="Assets/icon.png"/></Application></Applications></Package>"#,
            ),
            ("Assets/icon.png", icon.as_slice()),
        ]);
        let (path, mut file) = create_input("bin", &package);
        file.seek(SeekFrom::Start(11))
            .expect("position package handle");
        let position = file.stream_position().unwrap();
        let expected_length = file.metadata().unwrap().len();
        let logical_name = br"Z:\missing\nonexistent.appx";

        let mut required = 0usize;
        assert_eq!(
            call_package_handle(
                file.as_raw_handle() as isize,
                expected_length,
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        assert!(required > 0);
        assert_eq!(file.stream_position().unwrap(), position);
        let mut json = vec![0u8; required];
        assert_eq!(
            call_package_handle(
                file.as_raw_handle() as isize,
                expected_length,
                logical_name.as_ptr(),
                logical_name.len(),
                json.as_mut_ptr(),
                json.len(),
                &mut required,
                None,
            ),
            QL_OK
        );
        let json: serde_json::Value = serde_json::from_slice(&json[..required]).unwrap();
        assert_eq!(json["kind"], "package");
        assert_eq!(json["title"], "Handle Package - 1.2.3.4");
        assert!(json["text"]
            .as_str()
            .unwrap()
            .contains("Preview image: found"));

        required = 0;
        assert_eq!(
            call_package_icon_handle(
                file.as_raw_handle() as isize,
                expected_length,
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        assert!(required > 8);
        let mut packet = vec![0u8; required];
        assert_eq!(
            call_package_icon_handle(
                file.as_raw_handle() as isize,
                expected_length,
                logical_name.as_ptr(),
                logical_name.len(),
                packet.as_mut_ptr(),
                packet.len(),
                &mut required,
                None,
            ),
            QL_OK
        );
        assert_eq!(u32::from_le_bytes(packet[..4].try_into().unwrap()), 24);
        assert_eq!(u32::from_le_bytes(packet[4..8].try_into().unwrap()), 20);
        assert_eq!(file.stream_position().unwrap(), position);

        for call in [call_package_handle, call_package_icon_handle] {
            assert_eq!(
                call(
                    file.as_raw_handle() as isize,
                    expected_length + 1,
                    logical_name.as_ptr(),
                    logical_name.len(),
                    std::ptr::null_mut(),
                    0,
                    &mut required,
                    None,
                ),
                QL_ERROR_LENGTH_MISMATCH
            );
            assert_eq!(
                call(
                    file.as_raw_handle() as isize,
                    expected_length,
                    logical_name.as_ptr(),
                    logical_name.len(),
                    std::ptr::null_mut(),
                    0,
                    &mut required,
                    Some(always_cancel),
                ),
                QL_ERROR_CANCELLED
            );
        }
        assert_eq!(file.stream_position().unwrap(), position);

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn text_handle_preview_uses_only_a_bounded_logical_filename() {
        let (markdown_path, markdown_file) =
            create_input("txt", b"# Logical name controls format\n");
        let markdown = preview_json(&markdown_file, r"C:\missing\README.md");
        assert_eq!(markdown["kind"], "markdown");
        assert_eq!(markdown["title"], "README.md");

        let (csv_path, csv_file) = create_input("txt", "名称,值\nRust,安全\n".as_bytes());
        let csv = preview_json(&csv_file, "资料.csv");
        assert_eq!(csv["kind"], "table");
        assert!(csv["title"].as_str().unwrap().starts_with("资料.csv"));

        let (tsv_path, tsv_file) = create_input("txt", b"name\tvalue\nRust\thandle\n");
        let tsv = preview_json(&tsv_file, "data.tsv");
        assert_eq!(tsv["kind"], "table");
        assert!(tsv["title"].as_str().unwrap().starts_with("data.tsv"));

        let mut required = usize::MAX;
        let mut output = [0u8; 128];
        let overlong_name = vec![b'a'; MAX_LOGICAL_NAME_BYTES + 1];
        let status = call_text_handle(
            markdown_file.as_raw_handle() as isize,
            markdown_file.metadata().unwrap().len(),
            overlong_name.as_ptr(),
            overlong_name.len(),
            output.as_mut_ptr(),
            output.len(),
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_INVALID_ARGUMENT);
        assert_eq!(required, 0);
        let status = call_text_handle(
            markdown_file.as_raw_handle() as isize,
            markdown_file.metadata().unwrap().len(),
            std::ptr::null(),
            0,
            output.as_mut_ptr(),
            output.len(),
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_INVALID_ARGUMENT);

        drop(markdown_file);
        drop(csv_file);
        drop(tsv_file);
        let _ = fs::remove_file(markdown_path);
        let _ = fs::remove_file(csv_path);
        let _ = fs::remove_file(tsv_path);
    }

    #[test]
    fn executable_handle_preview_reads_from_zero_without_moving_caller_position() {
        let mut bytes = vec![0u8; 512];
        bytes[0..2].copy_from_slice(b"MZ");
        bytes[0x3C..0x40].copy_from_slice(&0x80u32.to_le_bytes());
        bytes[0x80..0x84].copy_from_slice(b"PE\0\0");
        let coff = 0x84usize;
        bytes[coff..coff + 2].copy_from_slice(&0x8664u16.to_le_bytes());
        bytes[coff + 4..coff + 8].copy_from_slice(&0x6543_2100u32.to_le_bytes());
        bytes[coff + 16..coff + 18].copy_from_slice(&0x70u16.to_le_bytes());
        bytes[coff + 18..coff + 20].copy_from_slice(&0x0022u16.to_le_bytes());
        let optional = coff + 20;
        bytes[optional..optional + 2].copy_from_slice(&0x20Bu16.to_le_bytes());
        bytes[optional + 16..optional + 20].copy_from_slice(&0x1234u32.to_le_bytes());
        bytes[optional + 24..optional + 32].copy_from_slice(&0x1400_0000u64.to_le_bytes());
        bytes[optional + 32..optional + 36].copy_from_slice(&0x1000u32.to_le_bytes());
        bytes[optional + 36..optional + 40].copy_from_slice(&0x200u32.to_le_bytes());
        bytes[optional + 56..optional + 60].copy_from_slice(&0x5000u32.to_le_bytes());
        bytes[optional + 68..optional + 70].copy_from_slice(&3u16.to_le_bytes());

        let (path, mut file) = create_input("bin", &bytes);
        file.seek(SeekFrom::Start(19))
            .expect("position executable handle");
        let position = file.stream_position().unwrap();
        let json = preview_json_with(
            call_executable_handle,
            &file,
            r"C:\missing\logical-demo.exe",
        );
        assert_eq!(json["kind"], "executable");
        assert_eq!(json["title"], "logical-demo.exe - x64");
        assert!(json["card"]["facts"]
            .as_array()
            .unwrap()
            .contains(&serde_json::json!({ "id": "architecture", "value": "x64" })));
        assert_eq!(file.stream_position().unwrap(), position);

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn torrent_handle_preview_is_bounded_and_reports_malformed_input() {
        let torrent = b"d8:announce16:https://tracker/4:infod6:lengthi123e4:name10:sample.binee";
        let (path, mut file) = create_input("bin", torrent);
        file.seek(SeekFrom::Start(7))
            .expect("position torrent handle");
        let position = file.stream_position().unwrap();
        let json = preview_json_with(call_torrent_handle, &file, r"C:\missing\logical.torrent");
        assert_eq!(json["kind"], "torrent");
        assert_eq!(json["title"], "sample.bin - 1 files");
        assert!(json["text"]
            .as_str()
            .unwrap()
            .contains("Tracker: https://tracker/"));
        assert_eq!(file.stream_position().unwrap(), position);
        drop(file);
        let _ = fs::remove_file(path);

        let (malformed_path, malformed_file) = create_input("bin", b"not-bencode");
        let logical_name = b"broken.torrent";
        let mut required = usize::MAX;
        let status = call_torrent_handle(
            malformed_file.as_raw_handle() as isize,
            malformed_file.metadata().unwrap().len(),
            logical_name.as_ptr(),
            logical_name.len(),
            std::ptr::null_mut(),
            0,
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_MALFORMED);
        assert_eq!(required, 0);
        drop(malformed_file);
        let _ = fs::remove_file(malformed_path);
    }

    #[test]
    fn mail_handle_preview_uses_pinned_bytes_without_moving_caller_position() {
        let mail = b"From: sender@example.test\r\nSubject: Pinned Outlook message\r\n\r\nbody";
        let (path, mut file) = create_input("bin", mail);
        file.seek(SeekFrom::Start(9)).expect("position mail handle");
        let position = file.stream_position().unwrap();
        let logical_path = r"C:\missing\logical.eml";

        let json = preview_json_with(call_mail_handle, &file, logical_path);

        assert_eq!(json["kind"], "mail");
        assert!(json["text"]
            .as_str()
            .unwrap()
            .contains("Subject: Pinned Outlook message"));
        assert_eq!(file.stream_position().unwrap(), position);

        let logical_name = b"logical.eml";
        let mut required = usize::MAX;
        assert_eq!(
            call_mail_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len() + 1,
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_LENGTH_MISMATCH
        );
        assert_eq!(required, 0);
        assert_eq!(
            call_mail_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
                Some(always_cancel),
            ),
            QL_ERROR_CANCELLED
        );
        assert_eq!(required, 0);

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn archive_handle_preview_uses_pinned_bytes_empty_root_and_buffer_contract() {
        let bytes = zip_bytes(&[
            ("folder/readme.txt", b"pinned archive content"),
            ("root.bin", b"\x01\x02"),
        ]);
        let (path, mut file) = create_input("bin", &bytes);
        file.seek(SeekFrom::Start(11))
            .expect("position archive handle");
        let position = file.stream_position().unwrap();
        let json = preview_json_with(call_archive_handle, &file, r"C:\does-not-exist\logical.zip");
        assert_eq!(json["kind"], "archive");
        assert_eq!(json["listing"]["rootName"], "logical.zip");
        assert_eq!(json["listing"]["rootPath"], "");
        assert_eq!(json["listing"]["canPreviewEntries"], true);
        assert!(json["listing"]["items"]
            .as_array()
            .unwrap()
            .iter()
            .any(|item| item["path"] == "folder/readme.txt"));
        assert_eq!(file.stream_position().unwrap(), position);

        let logical_name = b"logical.zip";
        let mut small = [0u8; 8];
        let mut required = usize::MAX;
        let status = call_archive_handle(
            file.as_raw_handle() as isize,
            file.metadata().unwrap().len(),
            logical_name.as_ptr(),
            logical_name.len(),
            small.as_mut_ptr(),
            small.len(),
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_BUFFER_TOO_SMALL);
        assert!(required > small.len());
        assert_eq!(file.stream_position().unwrap(), position);

        required = usize::MAX;
        assert_eq!(
            call_archive_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
                Some(always_cancel),
            ),
            QL_ERROR_CANCELLED
        );
        assert_eq!(required, 0);
        assert_eq!(
            call_archive_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len() + 1,
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_LENGTH_MISMATCH
        );
        assert_eq!(required, 0);

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn office_handle_preview_and_hero_use_same_pinned_file_without_moving_position() {
        let mut png = Cursor::new(Vec::new());
        image::DynamicImage::ImageRgba8(image::ImageBuffer::from_pixel(
            8,
            8,
            image::Rgba([20, 80, 160, 255]),
        ))
        .write_to(&mut png, image::ImageFormat::Png)
        .expect("encode Office image");
        let png = png.into_inner();
        let bytes = zip_bytes(&[
            (
                "word/document.xml",
                br#"<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Office HANDLE marker</w:t></w:r></w:p></w:body></w:document>"#,
            ),
            ("word/media/image1.png", &png),
        ]);
        let (path, mut file) = create_input("bin", &bytes);
        file.seek(SeekFrom::Start(13))
            .expect("position Office handle");
        let position = file.stream_position().unwrap();

        let json = preview_json_with(call_office_handle, &file, r"C:\missing\logical.docx");
        assert_eq!(json["kind"], "office");
        assert!(json["text"]
            .as_str()
            .unwrap()
            .contains("Office HANDLE marker"));
        assert_eq!(file.stream_position().unwrap(), position);

        let logical_name = b"logical.docx";
        let mut required = 0usize;
        assert_eq!(
            call_office_image_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        assert!(required > 8);
        let mut packet = vec![0u8; required];
        assert_eq!(
            call_office_image_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                packet.as_mut_ptr(),
                packet.len(),
                &mut required,
                None,
            ),
            QL_OK
        );
        assert_eq!(required, packet.len());
        assert!(u32::from_le_bytes(packet[..4].try_into().unwrap()) > 0);
        assert!(u32::from_le_bytes(packet[4..8].try_into().unwrap()) > 0);
        assert_eq!(file.stream_position().unwrap(), position);

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn office_pages_follow_the_preview_from_the_same_pinned_file() {
        let paragraph =
            r#"<w:p><w:pPr><w:pageBreakBefore/></w:pPr><w:r><w:t>Page</w:t></w:r></w:p>"#;
        let xml = format!(
            "<w:document><w:body>{}</w:body></w:document>",
            paragraph.repeat(50)
        );
        let bytes = zip_bytes(&[("word/document.xml", xml.as_bytes())]);
        let (path, mut file) = create_input("bin", &bytes);
        file.seek(SeekFrom::Start(13))
            .expect("position Office handle");
        let logical_name = r"C:\missing\logical.docx";

        let preview = preview_json_with(call_office_handle, &file, logical_name);
        let shown = preview["officeLayout"]["pages"].as_array().unwrap().len();
        assert_eq!(preview["officeLayout"]["representedPageCount"], 50);
        assert!(shown < 50);

        let next = office_pages(&file, logical_name, 0, shown as u32 + 1, 20).expect("next pages");
        assert_eq!(next["layoutKind"], "document");
        assert_eq!(next["pages"].as_array().unwrap().len(), 20);
        assert_eq!(next["pages"][0]["index"], shown + 1);
        assert_eq!(next["totalPageCount"], 50);
        assert_eq!(file.stream_position().unwrap(), 13);

        let status = |name, first, count| office_pages(&file, name, 0, first, count).err();
        assert_eq!(status(logical_name, 0, 4), Some(QL_ERROR_INVALID_ARGUMENT));
        assert_eq!(status(logical_name, 4, 0), Some(QL_ERROR_INVALID_ARGUMENT));
        assert_eq!(
            status(logical_name, 1, 10_000),
            Some(QL_ERROR_LIMIT_EXCEEDED)
        );
        assert_eq!(
            status(logical_name, u32::MAX, 1),
            Some(QL_ERROR_LIMIT_EXCEEDED)
        );
        assert_eq!(status("logical.xlsx", 1, 4), Some(QL_ERROR_MALFORMED));

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn office_pages_of_an_open_preview_stay_those_of_its_file() {
        let document = |text: &str| {
            let paragraph = format!(
                r#"<w:p><w:pPr><w:pageBreakBefore/></w:pPr><w:r><w:t>{text}</w:t></w:r></w:p>"#
            );
            let xml = format!(
                "<w:document><w:body>{}</w:body></w:document>",
                paragraph.repeat(200)
            );
            zip_bytes(&[("word/document.xml", xml.as_bytes())])
        };
        let (path, file) = create_input("bin", &document("Page"));
        let (other_path, other) = create_input("bin", &document("Another file"));
        let open_pages = ql_open_office_pages();

        for first in [17, 33, 150, 1, 200] {
            let kept = office_pages(&file, "a.docx", open_pages, first, 16).expect("pages");
            let read = office_pages(&file, "a.docx", 0, first, 16).expect("pages");
            assert_eq!(kept, read, "pages from {first}");
        }
        // Another file under the same ID is not taken for the first one.
        let answer = office_pages(&other, "a.docx", open_pages, 17, 1).expect("pages");
        assert!(answer.to_string().contains("Another file"));
        ql_close_office_pages(open_pages);
        // A request that comes late still gets its pages.
        let late = office_pages(&file, "a.docx", open_pages, 17, 1).expect("pages");
        assert_eq!(late["pages"][0]["index"], 17);

        drop((file, other));
        let _ = fs::remove_file(path);
        let _ = fs::remove_file(other_path);
    }

    #[test]
    fn office_layout_json_uses_image_references_instead_of_base64() {
        let mut encoded = Cursor::new(Vec::new());
        image::DynamicImage::ImageRgba8(image::ImageBuffer::from_pixel(
            8,
            6,
            image::Rgba([15, 90, 180, 255]),
        ))
        .write_to(&mut encoded, image::ImageFormat::Png)
        .expect("encode Office layout image");
        let image = encoded.into_inner();
        let bytes = zip_bytes(&[
            (
                "word/document.xml",
                br#"<w:document xmlns:w="w"><w:body><w:p><w:r><w:t>Lazy image</w:t></w:r></w:p><w:p><w:r><w:drawing><wp:inline><wp:extent cx="952500" cy="952500"/><a:graphic><a:graphicData><pic:pic><pic:blipFill><a:blip r:embed="rId1"/></pic:blipFill><pic:spPr/></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p></w:body></w:document>"#,
            ),
            (
                "word/_rels/document.xml.rels",
                br#"<Relationships><Relationship Id="rId1" Type="r/image" Target="media/image1.png"/></Relationships>"#,
            ),
            ("word/media/image1.png", image.as_slice()),
            ("word/media/../traversal.png", b"unsafe"),
            ("/word/media/absolute.png", b"unsafe"),
            (r"word\media\backslash.png", b"unsafe"),
        ]);
        let (path, file) = create_input("bin", &bytes);
        let json = preview_json_with(call_office_handle, &file, r"C:\missing\layout.docx");
        let items = json["officeLayout"]["pages"][0]["blocks"][1]["drawing"]["items"]
            .as_array()
            .expect("Office drawing items");
        let image_item = items
            .iter()
            .find(|item| item["kind"] == "image")
            .expect("Office image layout item");

        assert_eq!(
            items.iter().filter(|item| item["kind"] == "image").count(),
            1
        );
        assert_eq!(image_item["imageRef"], "word/media/image1.png");
        assert_eq!(image_item["imageByteLength"], image.len() as u64);
        assert_eq!(image_item["imageName"], "image1.png");
        assert_eq!(image_item["mimeType"], "image/png");
        assert!(image_item.get("imageBase64").is_none());
        assert!(!serde_json::to_string(&json)
            .expect("serialize Office preview")
            .contains("imageBase64"));

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn office_layout_with_the_most_large_images_stays_below_pipe_limit() {
        let image_count = preview::MAX_OFFICE_LAYOUT_IMAGES;
        let mut pixels = vec![0u8; 160 * 160 * 4];
        let mut state = 0x8f31_29abu32;
        for pixel in pixels.chunks_exact_mut(4) {
            state = state.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
            pixel[0] = (state >> 24) as u8;
            pixel[1] = (state >> 16) as u8;
            pixel[2] = (state >> 8) as u8;
            pixel[3] = 255;
        }
        let mut encoded = Cursor::new(Vec::new());
        image::DynamicImage::ImageRgba8(
            image::ImageBuffer::from_raw(160, 160, pixels).expect("large image pixels"),
        )
        .write_to(&mut encoded, image::ImageFormat::Png)
        .expect("encode large Office image");
        let image = encoded.into_inner();
        assert!(image.len() * image_count > 4 * 1024 * 1024);

        let mut slide =
            String::from(r#"<p:sld xmlns:p="p" xmlns:a="a" xmlns:r="r"><p:cSld><p:spTree>"#);
        let mut relationships = String::from(r#"<Relationships xmlns="rels">"#);
        for index in 1..=image_count {
            slide.push_str(&format!(
                r#"<p:pic><p:blipFill><a:blip r:embed="rId{index}"/></p:blipFill><p:spPr><a:xfrm><a:off x="{}" y="{}"/><a:ext cx="914400" cy="914400"/></a:xfrm></p:spPr></p:pic>"#,
                ((index - 1) % 6) * 1_000_000,
                ((index - 1) / 6) * 1_000_000,
            ));
            relationships.push_str(&format!(
                r#"<Relationship Id="rId{index}" Target="../media/image{index}.png"/>"#
            ));
        }
        slide.push_str("</p:spTree></p:cSld></p:sld>");
        relationships.push_str("</Relationships>");

        let mut writer = zip::ZipWriter::new(Cursor::new(Vec::new()));
        let options = zip::write::SimpleFileOptions::default()
            .compression_method(zip::CompressionMethod::Stored);
        for (name, payload) in [
            (
                "ppt/presentation.xml",
                br#"<p:presentation xmlns:p="p"><p:sldSz cx="9144000" cy="5143500"/></p:presentation>"#
                    .as_slice(),
            ),
            ("ppt/slides/slide1.xml", slide.as_bytes()),
            (
                "ppt/slides/_rels/slide1.xml.rels",
                relationships.as_bytes(),
            ),
        ] {
            writer.start_file(name, options).expect("start PPT part");
            writer.write_all(payload).expect("write PPT part");
        }
        for index in 1..=image_count {
            writer
                .start_file(format!("ppt/media/image{index}.png"), options)
                .expect("start PPT image");
            writer.write_all(&image).expect("write PPT image");
        }
        let bytes = writer.finish().expect("finish PPTX").into_inner();
        let (path, file) = create_input("bin", &bytes);
        let logical_name = b"large-images.pptx";
        let mut required = 0usize;
        assert_eq!(
            call_office_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        assert!(required < 4 * 1024 * 1024);
        let mut output = vec![0u8; required];
        assert_eq!(
            call_office_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                output.as_mut_ptr(),
                output.len(),
                &mut required,
                None,
            ),
            QL_OK
        );
        let json: serde_json::Value =
            serde_json::from_slice(&output[..required]).expect("large Office layout JSON");
        let image_items = json["officeLayout"]["pages"][0]["items"]
            .as_array()
            .expect("PPT layout items");
        assert_eq!(image_items.len(), image_count);
        assert!(image_items.iter().all(|item| {
            item.get("imageBase64").is_none()
                && item["imageRef"].as_str().is_some()
                && item["imageByteLength"] == image.len() as u64
        }));

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn office_layout_image_handle_decodes_exact_ref_and_preserves_position() {
        let mut encoded = Cursor::new(Vec::new());
        image::DynamicImage::ImageRgba8(image::ImageBuffer::from_pixel(
            2048,
            1024,
            image::Rgba([40, 120, 220, 128]),
        ))
        .write_to(&mut encoded, image::ImageFormat::Png)
        .expect("encode large Office raster");
        let image = encoded.into_inner();
        let bytes = zip_bytes(&[
            (
                "word/document.xml",
                br#"<w:document xmlns:w="w"><w:body/></w:document>"#,
            ),
            ("word/media/image1.png", image.as_slice()),
        ]);
        let (path, mut file) = create_input("bin", &bytes);
        file.seek(SeekFrom::Start(17))
            .expect("position Office layout image handle");
        let position = file.stream_position().unwrap();
        let logical_name = b"layout.docx";
        let image_ref = b"word/media/image1.png";
        let length = file.metadata().unwrap().len();

        let mut required = 0usize;
        assert_eq!(
            call_office_layout_image_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                image_ref.as_ptr(),
                image_ref.len(),
                1024,
                1024,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        assert_eq!(required, 8 + 1024 * 512 * 4);
        assert_eq!(file.stream_position().unwrap(), position);

        let mut small = vec![0u8; required - 1];
        assert_eq!(
            call_office_layout_image_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                image_ref.as_ptr(),
                image_ref.len(),
                1024,
                1024,
                small.as_mut_ptr(),
                small.len(),
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        let mut packet = vec![0u8; required];
        assert_eq!(
            call_office_layout_image_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                image_ref.as_ptr(),
                image_ref.len(),
                1024,
                1024,
                packet.as_mut_ptr(),
                packet.len(),
                &mut required,
                None,
            ),
            QL_OK
        );
        assert_eq!(u32::from_le_bytes(packet[..4].try_into().unwrap()), 1024);
        assert_eq!(u32::from_le_bytes(packet[4..8].try_into().unwrap()), 512);
        assert_eq!(&packet[8..12], &[110, 60, 20, 128]);
        assert_eq!(file.stream_position().unwrap(), position);

        for (target_width, target_height) in [(0, 64), (64, 0), (2049, 64), (64, 2049)] {
            assert_eq!(
                call_office_layout_image_handle(
                    file.as_raw_handle() as isize,
                    length,
                    logical_name.as_ptr(),
                    logical_name.len(),
                    image_ref.as_ptr(),
                    image_ref.len(),
                    target_width,
                    target_height,
                    std::ptr::null_mut(),
                    0,
                    &mut required,
                    None,
                ),
                QL_ERROR_INVALID_ARGUMENT
            );
            assert_eq!(required, 0);
        }
        assert_eq!(file.stream_position().unwrap(), position);

        assert_eq!(
            call_office_layout_image_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                image_ref.as_ptr(),
                image_ref.len(),
                64,
                64,
                std::ptr::null_mut(),
                0,
                std::ptr::null_mut(),
                None,
            ),
            QL_ERROR_INVALID_ARGUMENT
        );
        assert_eq!(file.stream_position().unwrap(), position);

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn office_layout_image_handle_rejects_untrusted_refs_and_bad_entries() {
        let mut encoded = Cursor::new(Vec::new());
        image::DynamicImage::ImageRgba8(image::ImageBuffer::from_pixel(
            4,
            3,
            image::Rgba([1, 2, 3, 255]),
        ))
        .write_to(&mut encoded, image::ImageFormat::Png)
        .expect("encode Office image");
        let image = encoded.into_inner();
        let bytes = zip_bytes(&[
            ("word/media/image.png", image.as_slice()),
            ("word/media/not-image.png", b"not a PNG"),
        ]);
        let (path, file) = create_input("bin", &bytes);
        let logical_name = b"layout.docx";
        let length = file.metadata().unwrap().len();
        let mut required = usize::MAX;

        for image_ref in [
            "/word/media/image.png",
            r"word\media\image.png",
            "word/media/../image.png",
            "word/media/./image.png",
            "ppt/media/image.png",
            "C:/word/media/image.png",
        ] {
            assert_eq!(
                call_office_layout_image_handle(
                    file.as_raw_handle() as isize,
                    length,
                    logical_name.as_ptr(),
                    logical_name.len(),
                    image_ref.as_ptr(),
                    image_ref.len(),
                    64,
                    64,
                    std::ptr::null_mut(),
                    0,
                    &mut required,
                    None,
                ),
                QL_ERROR_INVALID_ARGUMENT,
                "unexpected status for {image_ref}"
            );
            assert_eq!(required, 0);
        }

        for image_ref in ["word/media/missing.png", "word/media/not-image.png"] {
            assert_eq!(
                call_office_layout_image_handle(
                    file.as_raw_handle() as isize,
                    length,
                    logical_name.as_ptr(),
                    logical_name.len(),
                    image_ref.as_ptr(),
                    image_ref.len(),
                    64,
                    64,
                    std::ptr::null_mut(),
                    0,
                    &mut required,
                    None,
                ),
                QL_ERROR_MALFORMED,
                "unexpected status for {image_ref}"
            );
            assert_eq!(required, 0);
        }

        let overlong_ref = vec![b'a'; MAX_OFFICE_IMAGE_REF_BYTES + 1];
        assert_eq!(
            call_office_layout_image_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                overlong_ref.as_ptr(),
                overlong_ref.len(),
                64,
                64,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_INVALID_ARGUMENT
        );

        drop(file);
        let _ = fs::remove_file(path);

        let oversized = vec![0u8; preview::MAX_OFFICE_LAYOUT_IMAGE_BYTES as usize + 1];
        let bytes = zip_bytes(&[("word/media/large.png", oversized.as_slice())]);
        let (oversized_path, oversized_file) = create_input("bin", &bytes);
        let image_ref = b"word/media/large.png";
        assert_eq!(
            call_office_layout_image_handle(
                oversized_file.as_raw_handle() as isize,
                oversized_file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                image_ref.as_ptr(),
                image_ref.len(),
                64,
                64,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_LIMIT_EXCEEDED
        );
        drop(oversized_file);
        let _ = fs::remove_file(oversized_path);
    }

    #[test]
    fn office_layout_image_handle_enforces_handle_length_and_cancel_contract() {
        let mut encoded = Cursor::new(Vec::new());
        image::DynamicImage::ImageRgba8(image::ImageBuffer::from_pixel(
            2,
            2,
            image::Rgba([1, 2, 3, 255]),
        ))
        .write_to(&mut encoded, image::ImageFormat::Png)
        .expect("encode Office image");
        let image = encoded.into_inner();
        let bytes = zip_bytes(&[("word/media/image.png", image.as_slice())]);
        let (path, mut file) = create_input("bin", &bytes);
        file.seek(SeekFrom::Start(9))
            .expect("position Office layout source");
        let position = file.stream_position().unwrap();
        let logical_name = b"layout.docx";
        let image_ref = b"word/media/image.png";
        let length = file.metadata().unwrap().len();
        let mut required = usize::MAX;

        assert_eq!(
            call_office_layout_image_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                image_ref.as_ptr(),
                image_ref.len(),
                2,
                2,
                std::ptr::null_mut(),
                0,
                &mut required,
                Some(always_cancel),
            ),
            QL_ERROR_CANCELLED
        );
        assert_eq!(required, 0);
        assert_eq!(
            call_office_layout_image_handle(
                file.as_raw_handle() as isize,
                length + 1,
                logical_name.as_ptr(),
                logical_name.len(),
                image_ref.as_ptr(),
                image_ref.len(),
                2,
                2,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_LENGTH_MISMATCH
        );
        assert_eq!(
            call_office_layout_image_handle(
                0,
                0,
                logical_name.as_ptr(),
                logical_name.len(),
                image_ref.as_ptr(),
                image_ref.len(),
                2,
                2,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_INVALID_HANDLE
        );
        // SAFETY: This returns a borrowed pseudo-handle; validation rejects it as a non-file.
        let thread = unsafe { windows::Win32::System::Threading::GetCurrentThread() };
        assert_eq!(
            call_office_layout_image_handle(
                thread.0 as isize,
                0,
                logical_name.as_ptr(),
                logical_name.len(),
                image_ref.as_ptr(),
                image_ref.len(),
                2,
                2,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_INVALID_HANDLE
        );
        assert_eq!(required, 0);
        assert_eq!(file.stream_position().unwrap(), position);

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn static_image_handle_decodes_ico_without_moving_caller_position() {
        let mut encoded = Cursor::new(Vec::new());
        image::DynamicImage::ImageRgba8(image::ImageBuffer::from_pixel(
            16,
            8,
            image::Rgba([30, 120, 220, 255]),
        ))
        .write_to(&mut encoded, image::ImageFormat::Ico)
        .expect("encode ICO");
        let (path, mut file) = create_input("bin", &encoded.into_inner());
        file.seek(SeekFrom::Start(7))
            .expect("position image handle");
        let position = file.stream_position().unwrap();
        let logical_name = b"logical.ico";
        let mut required = 0usize;
        assert_eq!(
            call_image_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                8,
                8,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        let mut packet = vec![0u8; required];
        assert_eq!(
            call_image_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                8,
                8,
                packet.as_mut_ptr(),
                packet.len(),
                &mut required,
                None,
            ),
            QL_OK
        );
        assert_eq!(u32::from_le_bytes(packet[..4].try_into().unwrap()), 8);
        assert_eq!(u32::from_le_bytes(packet[4..8].try_into().unwrap()), 4);
        assert_eq!(u32::from_le_bytes(packet[8..12].try_into().unwrap()), 16);
        assert_eq!(u32::from_le_bytes(packet[12..16].try_into().unwrap()), 8);
        assert_eq!(file.stream_position().unwrap(), position);

        let wrong_name = b"logical.avif";
        required = usize::MAX;
        assert_eq!(
            call_image_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                wrong_name.as_ptr(),
                wrong_name.len(),
                8,
                8,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_INVALID_ARGUMENT
        );
        assert_eq!(required, 0);
        assert_eq!(file.stream_position().unwrap(), position);

        drop(file);
        let _ = fs::remove_file(path);

        let mut png = Cursor::new(Vec::new());
        image::DynamicImage::ImageRgba8(image::ImageBuffer::from_pixel(
            2,
            2,
            image::Rgba([10, 20, 30, 255]),
        ))
        .write_to(&mut png, image::ImageFormat::Png)
        .expect("encode PNG");
        let (path, file) = create_input("bin", &png.into_inner());
        required = usize::MAX;
        assert_eq!(
            call_image_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                8,
                8,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_MALFORMED
        );
        assert_eq!(required, 0);
        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn gif_handle_decodes_static_and_animation_packets_without_moving_caller_position() {
        let mut encoded = Vec::new();
        {
            let mut encoder = gif::Encoder::new(&mut encoded, 2, 1, &[]).expect("GIF encoder");
            let mut first_pixels = vec![255, 0, 0, 255, 0, 255, 0, 255];
            let mut first = gif::Frame::from_rgba_speed(2, 1, &mut first_pixels, 10);
            first.delay = 2;
            encoder.write_frame(&first).expect("first GIF frame");
            let mut second_pixels = vec![0, 0, 255, 255, 255, 255, 0, 255];
            let mut second = gif::Frame::from_rgba_speed(2, 1, &mut second_pixels, 10);
            second.delay = 3;
            encoder.write_frame(&second).expect("second GIF frame");
        }
        let (path, mut file) = create_input("bin", &encoded);
        file.seek(SeekFrom::Start(5)).expect("position GIF handle");
        let position = file.stream_position().unwrap();
        let logical_name = b"logical.gif";
        let length = file.metadata().unwrap().len();

        let mut required = 0usize;
        assert_eq!(
            call_image_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        assert!(required > 28);
        assert_eq!(file.stream_position().unwrap(), position);

        required = usize::MAX;
        assert_eq!(
            call_image_with_waveform_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_INVALID_ARGUMENT
        );
        assert_eq!(
            required, 0,
            "GIF must never enter the native RGB waveform path"
        );
        assert_eq!(file.stream_position().unwrap(), position);

        required = 0;
        assert_eq!(
            call_gif_frames_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        let mut packet = vec![0u8; required];
        assert_eq!(
            call_gif_frames_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                packet.as_mut_ptr(),
                packet.len(),
                &mut required,
                None,
            ),
            QL_OK
        );
        assert_eq!(u32::from_le_bytes(packet[..4].try_into().unwrap()), 2);
        assert_eq!(u32::from_le_bytes(packet[4..8].try_into().unwrap()), 2);
        assert_eq!(u32::from_le_bytes(packet[8..12].try_into().unwrap()), 1);
        assert_eq!(file.stream_position().unwrap(), position);

        let mut generic_required = 0usize;
        assert_eq!(
            call_animation_frames_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                std::ptr::null_mut(),
                0,
                &mut generic_required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        let mut generic_packet = vec![0u8; generic_required];
        assert_eq!(
            call_animation_frames_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                generic_packet.as_mut_ptr(),
                generic_packet.len(),
                &mut generic_required,
                None,
            ),
            QL_OK
        );
        assert_eq!(generic_packet, packet);
        assert_eq!(file.stream_position().unwrap(), position);

        let wrong_name = b"logical.png";
        required = usize::MAX;
        assert_eq!(
            call_gif_frames_handle(
                file.as_raw_handle() as isize,
                length,
                wrong_name.as_ptr(),
                wrong_name.len(),
                2,
                1,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_INVALID_ARGUMENT
        );
        assert_eq!(required, 0);

        required = usize::MAX;
        assert_eq!(
            call_gif_frames_handle(
                file.as_raw_handle() as isize,
                length + 1,
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_LENGTH_MISMATCH
        );
        assert_eq!(required, 0);

        required = usize::MAX;
        assert_eq!(
            call_gif_frames_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                std::ptr::null_mut(),
                0,
                &mut required,
                Some(always_cancel),
            ),
            QL_ERROR_CANCELLED
        );
        assert_eq!(required, 0);

        drop(file);
        let _ = fs::remove_file(path);

        let (path, file) = create_input("bin", b"not a GIF image");
        required = usize::MAX;
        assert_eq!(
            call_gif_frames_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_MALFORMED
        );
        assert_eq!(required, 0);
        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn animation_handle_decodes_apng_and_rejects_static_webp_without_moving_position() {
        let mut apng = Vec::new();
        {
            let mut encoder = png::Encoder::new(&mut apng, 2, 1);
            encoder.set_color(png::ColorType::Rgba);
            encoder.set_depth(png::BitDepth::Eight);
            encoder.set_animated(2, 0).expect("enable APNG");
            let mut writer = encoder.write_header().expect("write APNG header");
            writer.set_frame_delay(1, 10).expect("first APNG delay");
            writer
                .write_image_data(&[255, 0, 0, 255, 255, 0, 0, 255])
                .expect("first APNG frame");
            writer.set_frame_delay(2, 10).expect("second APNG delay");
            writer
                .write_image_data(&[0, 255, 0, 255, 0, 255, 0, 255])
                .expect("second APNG frame");
            writer.finish().expect("finish APNG");
        }

        let (path, mut file) = create_input("bin", &apng);
        file.seek(SeekFrom::Start(7)).expect("position APNG handle");
        let position = file.stream_position().unwrap();
        let logical_name = b"logical.png";
        let length = file.metadata().unwrap().len();
        let mut required = 0usize;
        assert_eq!(
            call_animation_frames_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        let mut packet = vec![0u8; required];
        assert_eq!(
            call_animation_frames_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                packet.as_mut_ptr(),
                packet.len(),
                &mut required,
                None,
            ),
            QL_OK
        );
        assert_eq!(u32::from_le_bytes(packet[..4].try_into().unwrap()), 2);
        assert_eq!(u32::from_le_bytes(packet[4..8].try_into().unwrap()), 2);
        assert_eq!(u32::from_le_bytes(packet[8..12].try_into().unwrap()), 1);
        assert_eq!(file.stream_position().unwrap(), position);

        let mut legacy_required = usize::MAX;
        assert_eq!(
            call_gif_frames_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                std::ptr::null_mut(),
                0,
                &mut legacy_required,
                None,
            ),
            QL_ERROR_INVALID_ARGUMENT
        );
        assert_eq!(legacy_required, 0);
        assert_eq!(file.stream_position().unwrap(), position);
        drop(file);
        let _ = fs::remove_file(path);

        let mut webp = Cursor::new(Vec::new());
        image::DynamicImage::ImageRgba8(image::ImageBuffer::from_pixel(
            2,
            1,
            image::Rgba([10, 20, 30, 255]),
        ))
        .write_to(&mut webp, image::ImageFormat::WebP)
        .expect("encode static WebP");
        let (path, mut file) = create_input("bin", &webp.into_inner());
        file.seek(SeekFrom::Start(3)).expect("position WebP handle");
        let position = file.stream_position().unwrap();
        let logical_name = b"logical.webp";
        let mut required = usize::MAX;
        assert_eq!(
            call_animation_frames_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_MALFORMED
        );
        assert_eq!(required, 0);
        assert_eq!(file.stream_position().unwrap(), position);
        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn static_image_handle_decodes_svg_without_path_or_external_resources() {
        let svg = br##"<svg xmlns="http://www.w3.org/2000/svg" width="40" height="20">
            <image href="missing.png" width="40" height="20"/>
            <rect width="20" height="20" fill="#2463eb"/>
        </svg>"##;
        let (path, mut file) = create_input("bin", svg);
        file.seek(SeekFrom::Start(9)).expect("position SVG handle");
        let position = file.stream_position().unwrap();
        let logical_name = b"missing-logical.svg";
        let mut required = 0usize;
        assert_eq!(
            call_image_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                20,
                20,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        let mut packet = vec![0u8; required];
        assert_eq!(
            call_image_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                20,
                20,
                packet.as_mut_ptr(),
                packet.len(),
                &mut required,
                None,
            ),
            QL_OK
        );
        assert_eq!(u32::from_le_bytes(packet[..4].try_into().unwrap()), 20);
        assert_eq!(u32::from_le_bytes(packet[4..8].try_into().unwrap()), 10);
        assert_eq!(u32::from_le_bytes(packet[8..12].try_into().unwrap()), 40);
        assert_eq!(u32::from_le_bytes(packet[12..16].try_into().unwrap()), 20);
        assert_eq!(file.stream_position().unwrap(), position);
        assert!(packet[28..].chunks_exact(4).any(|pixel| pixel[3] != 0));

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn raster_image_handle_decodes_png_without_moving_caller_position() {
        let mut png_bytes = Vec::new();
        {
            let mut encoder = png::Encoder::new(&mut png_bytes, 2, 1);
            encoder.set_color(png::ColorType::Rgba);
            encoder.set_depth(png::BitDepth::Eight);
            encoder
                .write_header()
                .unwrap()
                .write_image_data(&[255, 0, 0, 255, 0, 255, 0, 128])
                .unwrap();
        }
        let (path, mut file) = create_input("bin", &png_bytes);
        file.seek(SeekFrom::Start(5)).expect("position PNG handle");
        let position = file.stream_position().unwrap();
        let logical_name = b"missing-logical.png";
        let mut required = 0;
        assert_eq!(
            call_image_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        let mut packet = vec![0; required];
        assert_eq!(
            call_image_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                2,
                1,
                packet.as_mut_ptr(),
                packet.len(),
                &mut required,
                None,
            ),
            QL_OK
        );
        assert_eq!(u32::from_le_bytes(packet[..4].try_into().unwrap()), 2);
        assert_eq!(u32::from_le_bytes(packet[4..8].try_into().unwrap()), 1);
        assert_eq!(file.stream_position().unwrap(), position);
        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn raster_image_handle_sizes_output_before_full_pixel_decode() {
        const EDGE: u32 = MAX_IMAGE_RASTER_DIMENSION;
        let raster_bytes = usize::try_from(EDGE).unwrap() * usize::try_from(EDGE).unwrap() * 4;
        let claimed_file_bytes = u32::try_from(54 + raster_bytes).unwrap();
        let mut truncated_bmp = vec![0u8; 54];
        truncated_bmp[0..2].copy_from_slice(b"BM");
        truncated_bmp[2..6].copy_from_slice(&claimed_file_bytes.to_le_bytes());
        truncated_bmp[10..14].copy_from_slice(&54u32.to_le_bytes());
        truncated_bmp[14..18].copy_from_slice(&40u32.to_le_bytes());
        truncated_bmp[18..22].copy_from_slice(&(EDGE as i32).to_le_bytes());
        truncated_bmp[22..26].copy_from_slice(&(EDGE as i32).to_le_bytes());
        truncated_bmp[26..28].copy_from_slice(&1u16.to_le_bytes());
        truncated_bmp[28..30].copy_from_slice(&32u16.to_le_bytes());
        truncated_bmp[34..38].copy_from_slice(&(raster_bytes as u32).to_le_bytes());

        let (path, mut file) = create_input("bin", &truncated_bmp);
        file.seek(SeekFrom::Start(7))
            .expect("position truncated BMP handle");
        let position = file.stream_position().unwrap();
        let logical_name = b"truncated.bmp";
        let length = file.metadata().unwrap().len();

        let mut required = 0usize;
        assert_eq!(
            call_image_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                EDGE,
                EDGE,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        assert_eq!(required, IMAGE_PACKET_HEADER_BYTES + raster_bytes);
        assert!(required > 8 * 1024 * 1024);

        let mut waveform_required = 0usize;
        assert_eq!(
            call_image_with_waveform_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                EDGE,
                EDGE,
                std::ptr::null_mut(),
                0,
                &mut waveform_required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        assert_eq!(
            waveform_required,
            IMAGE_WAVEFORM_PACKET_HEADER_BYTES + raster_bytes + IMAGE_WAVEFORM_DENSITY_BYTES
        );
        assert_eq!(file.stream_position().unwrap(), position);

        STATIC_IMAGE_PREFLIGHT_CANCEL_POLLS.store(0, Ordering::SeqCst);
        let mut cancelled_required = usize::MAX;
        assert_eq!(
            call_image_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                EDGE,
                EDGE,
                std::ptr::null_mut(),
                0,
                &mut cancelled_required,
                Some(cancel_static_image_after_preflight),
            ),
            QL_ERROR_CANCELLED
        );
        assert_eq!(cancelled_required, 0);

        STATIC_IMAGE_PREFLIGHT_CANCEL_POLLS.store(0, Ordering::SeqCst);
        cancelled_required = usize::MAX;
        assert_eq!(
            call_image_with_waveform_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                EDGE,
                EDGE,
                std::ptr::null_mut(),
                0,
                &mut cancelled_required,
                Some(cancel_static_image_after_preflight),
            ),
            QL_ERROR_CANCELLED
        );
        assert_eq!(cancelled_required, 0);
        assert_eq!(file.stream_position().unwrap(), position);

        let mut exact = vec![0u8; required];
        assert_eq!(
            call_image_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                EDGE,
                EDGE,
                exact.as_mut_ptr(),
                exact.len(),
                &mut required,
                None,
            ),
            QL_ERROR_MALFORMED
        );
        assert_eq!(file.stream_position().unwrap(), position);

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn image_waveform_handle_returns_exact_extended_packet_in_one_decode_contract() {
        let mut png_bytes = Vec::new();
        {
            let mut encoder = png::Encoder::new(&mut png_bytes, 4, 1);
            encoder.set_color(png::ColorType::Rgba);
            encoder.set_depth(png::BitDepth::Eight);
            encoder
                .write_header()
                .unwrap()
                .write_image_data(&[
                    255, 0, 0, 255, // opaque red
                    0, 255, 0, 128, // translucent green
                    0, 0, 255, 0, // transparent blue: excluded from the density scope
                    255, 255, 255, 255, // opaque white
                ])
                .unwrap();
        }

        let (path, mut file) = create_input("bin", &png_bytes);
        file.seek(SeekFrom::Start(5))
            .expect("position PNG waveform handle");
        let position = file.stream_position().unwrap();
        let logical_name = b"waveform.png";
        let length = file.metadata().unwrap().len();
        let expected_packet_bytes =
            IMAGE_WAVEFORM_PACKET_HEADER_BYTES + 4 * 4 + IMAGE_WAVEFORM_DENSITY_BYTES;

        let mut required = usize::MAX;
        assert_eq!(
            call_image_with_waveform_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                4,
                1,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        assert_eq!(required, expected_packet_bytes);
        assert_eq!(file.stream_position().unwrap(), position);

        let mut undersized = vec![0u8; required - 1];
        let mut still_required = 0usize;
        assert_eq!(
            call_image_with_waveform_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                4,
                1,
                undersized.as_mut_ptr(),
                undersized.len(),
                &mut still_required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        assert_eq!(still_required, expected_packet_bytes);

        let mut packet = vec![0u8; required];
        assert_eq!(
            call_image_with_waveform_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                4,
                1,
                packet.as_mut_ptr(),
                packet.len(),
                &mut required,
                None,
            ),
            QL_OK
        );
        assert_eq!(required, packet.len());
        assert_eq!(file.stream_position().unwrap(), position);

        let header: Vec<u32> = packet[..IMAGE_WAVEFORM_PACKET_HEADER_BYTES]
            .chunks_exact(4)
            .map(|bytes| u32::from_le_bytes(bytes.try_into().unwrap()))
            .collect();
        assert_eq!(header[0..4], [4, 1, 4, 1]);
        assert_eq!(header[7], IMAGE_WAVEFORM_WIDTH);
        assert_eq!(header[8], IMAGE_WAVEFORM_HEIGHT);
        assert_eq!(header[9] as usize, IMAGE_WAVEFORM_DENSITY_BYTES);

        let raster =
            &packet[IMAGE_WAVEFORM_PACKET_HEADER_BYTES..IMAGE_WAVEFORM_PACKET_HEADER_BYTES + 16];
        assert_eq!(
            raster,
            &[
                0, 0, 255, 255, // red BGRA
                0, 128, 0, 128, // premultiplied translucent green BGRA
                0, 0, 0, 0, // transparent blue becomes transparent BGRA
                255, 255, 255, 255, // white BGRA
            ]
        );
        let density = &packet[IMAGE_WAVEFORM_PACKET_HEADER_BYTES + 16..];
        let plane = IMAGE_WAVEFORM_PLANE_BYTES;
        assert!(density[0] > 0, "red at x=0 belongs at row 0");
        assert!(
            density[plane + 48] > 0,
            "green at x=1 belongs at row 0, column 48"
        );
        assert!(
            density[2 * plane + 144] > 0,
            "white at x=3 contributes blue at row 0, column 144"
        );
        for channel in 0..IMAGE_WAVEFORM_CHANNELS {
            for row in 0..IMAGE_WAVEFORM_HEIGHT as usize {
                assert_eq!(
                    density[channel * plane + row * IMAGE_WAVEFORM_WIDTH as usize + 96],
                    0,
                    "fully transparent x=2 must not contribute to any channel"
                );
            }
        }

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn image_waveform_handle_supports_all_native_static_raster_formats() {
        let formats = [
            (ImageFormat::Png, "png"),
            (ImageFormat::Jpeg, "jpg"),
            (ImageFormat::Bmp, "bmp"),
            (ImageFormat::Tiff, "tiff"),
            (ImageFormat::WebP, "webp"),
        ];
        for (format, extension) in formats {
            let mut encoded = Cursor::new(Vec::new());
            image::DynamicImage::ImageRgb8(image::ImageBuffer::from_fn(3, 2, |x, y| {
                image::Rgb([
                    (30 + x * 50) as u8,
                    (40 + y * 80) as u8,
                    (200 - x * 20) as u8,
                ])
            }))
            .write_to(&mut encoded, format)
            .unwrap_or_else(|error| panic!("encode {extension}: {error}"));
            let (path, mut file) = create_input("bin", &encoded.into_inner());
            file.seek(SeekFrom::Start(3))
                .unwrap_or_else(|error| panic!("position {extension}: {error}"));
            let position = file.stream_position().unwrap();
            let logical_name = format!("sample.{extension}");
            let logical_name = logical_name.as_bytes();
            let length = file.metadata().unwrap().len();
            let mut required = 0usize;
            assert_eq!(
                call_image_with_waveform_handle(
                    file.as_raw_handle() as isize,
                    length,
                    logical_name.as_ptr(),
                    logical_name.len(),
                    3,
                    2,
                    std::ptr::null_mut(),
                    0,
                    &mut required,
                    None,
                ),
                QL_ERROR_BUFFER_TOO_SMALL,
                "{extension}"
            );
            assert_eq!(
                required,
                IMAGE_WAVEFORM_PACKET_HEADER_BYTES + 3 * 2 * 4 + IMAGE_WAVEFORM_DENSITY_BYTES,
                "{extension}"
            );
            let mut packet = vec![0u8; required];
            assert_eq!(
                call_image_with_waveform_handle(
                    file.as_raw_handle() as isize,
                    length,
                    logical_name.as_ptr(),
                    logical_name.len(),
                    3,
                    2,
                    packet.as_mut_ptr(),
                    packet.len(),
                    &mut required,
                    None,
                ),
                QL_OK,
                "{extension}"
            );
            assert_eq!(file.stream_position().unwrap(), position, "{extension}");
            assert!(
                packet[IMAGE_WAVEFORM_PACKET_HEADER_BYTES + 3 * 2 * 4..]
                    .iter()
                    .any(|value| *value != 0),
                "{extension} density"
            );
            drop(file);
            let _ = fs::remove_file(path);
        }
    }

    #[test]
    fn image_waveform_handle_supports_svg_and_enforces_v2_boundaries() {
        let svg = br##"<svg xmlns="http://www.w3.org/2000/svg" width="40" height="20">
            <rect width="20" height="20" fill="#ff0000" fill-opacity="0.5"/>
            <rect x="20" width="20" height="20" fill="#00ff00"/>
        </svg>"##;
        let (path, mut file) = create_input("bin", svg);
        file.seek(SeekFrom::Start(7))
            .expect("position SVG waveform handle");
        let position = file.stream_position().unwrap();
        let logical_name = b"scope.svg";
        let length = file.metadata().unwrap().len();
        let mut required = 0usize;
        assert_eq!(
            call_image_with_waveform_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                20,
                20,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_BUFFER_TOO_SMALL
        );
        let mut packet = vec![0u8; required];
        assert_eq!(
            call_image_with_waveform_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                20,
                20,
                packet.as_mut_ptr(),
                packet.len(),
                &mut required,
                None,
            ),
            QL_OK
        );
        assert_eq!(u32::from_le_bytes(packet[..4].try_into().unwrap()), 20);
        assert_eq!(u32::from_le_bytes(packet[4..8].try_into().unwrap()), 10);
        assert!(packet[IMAGE_WAVEFORM_PACKET_HEADER_BYTES + 20 * 10 * 4..]
            .iter()
            .any(|value| *value != 0));
        assert_eq!(file.stream_position().unwrap(), position);

        required = usize::MAX;
        assert_eq!(
            call_image_with_waveform_handle(
                file.as_raw_handle() as isize,
                length + 1,
                logical_name.as_ptr(),
                logical_name.len(),
                20,
                20,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_LENGTH_MISMATCH
        );
        assert_eq!(required, 0);

        required = usize::MAX;
        assert_eq!(
            call_image_with_waveform_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                20,
                20,
                std::ptr::null_mut(),
                0,
                &mut required,
                Some(always_cancel),
            ),
            QL_ERROR_CANCELLED
        );
        assert_eq!(required, 0);

        required = usize::MAX;
        assert_eq!(
            call_image_with_waveform_handle(
                0,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                20,
                20,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_INVALID_HANDLE
        );
        assert_eq!(required, 0);

        assert_eq!(
            call_image_with_waveform_handle(
                file.as_raw_handle() as isize,
                length,
                logical_name.as_ptr(),
                logical_name.len(),
                20,
                20,
                std::ptr::null_mut(),
                0,
                std::ptr::null_mut(),
                None,
            ),
            QL_ERROR_INVALID_ARGUMENT
        );
        assert_eq!(file.stream_position().unwrap(), position);

        drop(file);
        let _ = fs::remove_file(path);

        let (path, file) = create_input("bin", b"not a PNG");
        let png_name = b"bad.png";
        required = usize::MAX;
        assert_eq!(
            call_image_with_waveform_handle(
                file.as_raw_handle() as isize,
                file.metadata().unwrap().len(),
                png_name.as_ptr(),
                png_name.len(),
                20,
                20,
                std::ptr::null_mut(),
                0,
                &mut required,
                None,
            ),
            QL_ERROR_MALFORMED
        );
        assert_eq!(required, 0);
        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn image_waveform_sampling_matches_the_one_million_grid_budget() {
        assert_eq!(ImageWaveformAccumulator::new(1000, 1000).sample_step, 1);
        assert_eq!(ImageWaveformAccumulator::new(1001, 1000).sample_step, 2);
        assert_eq!(ImageWaveformAccumulator::new(2048, 2048).sample_step, 3);
    }

    #[test]
    fn archive_entry_handle_extracts_original_zip_index_without_logical_path() {
        let bytes = zip_bytes(&[(r"folder\item.txt", b"entry from pinned ZIP")]);
        let (path, mut file) = create_input("bin", &bytes);
        file.seek(SeekFrom::Start(9))
            .expect("position archive entry handle");
        let position = file.stream_position().unwrap();
        let logical_name = br"C:\missing\renamed.zip";
        let entry_path = b"folder/item.txt";
        let mut required = usize::MAX;

        let status = call_archive_entry_handle(
            file.as_raw_handle() as isize,
            file.metadata().unwrap().len(),
            logical_name.as_ptr(),
            logical_name.len(),
            entry_path.as_ptr(),
            entry_path.len(),
            std::ptr::null_mut(),
            0,
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_BUFFER_TOO_SMALL);
        assert!(required > 0);
        assert_eq!(file.stream_position().unwrap(), position);

        let mut output = vec![0u8; required];
        let status = call_archive_entry_handle(
            file.as_raw_handle() as isize,
            file.metadata().unwrap().len(),
            logical_name.as_ptr(),
            logical_name.len(),
            entry_path.as_ptr(),
            entry_path.len(),
            output.as_mut_ptr(),
            output.len(),
            &mut required,
            None,
        );
        assert_eq!(status, QL_OK);
        let extracted = std::str::from_utf8(&output[..required])
            .expect("UTF-8 extraction path")
            .to_string();
        assert_eq!(
            fs::read(&extracted).expect("read extracted entry"),
            b"entry from pinned ZIP"
        );
        assert_eq!(file.stream_position().unwrap(), position);
        preview::discard_archive_extract_path(&extracted);

        required = usize::MAX;
        assert_eq!(
            call_archive_entry_handle(
                0,
                0,
                logical_name.as_ptr(),
                logical_name.len(),
                entry_path.as_ptr(),
                entry_path.len(),
                std::ptr::null_mut(),
                0,
                &mut required,
                Some(always_cancel),
            ),
            QL_ERROR_CANCELLED
        );
        assert_eq!(required, 0);

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn archive_entry_output_handle_streams_without_moving_caller_positions() {
        let expected = b"entry streamed directly into caller output";
        let bytes = zip_bytes(&[(r"folder\item.txt", expected)]);
        let (source_path, mut source) = create_input("bin", &bytes);
        source
            .seek(SeekFrom::Start(9))
            .expect("position archive source handle");
        let source_position = source.stream_position().unwrap();
        let (output_path, mut output) = create_output("bin", &[]);
        output
            .seek(SeekFrom::Start(23))
            .expect("position archive output handle");
        let output_position = output.stream_position().unwrap();
        let logical_name = br"C:\missing\renamed.zip";
        let entry_path = b"folder/item.txt";
        let mut written = u64::MAX;

        let status = call_archive_entry_output_handle(
            source.as_raw_handle() as isize,
            source.metadata().unwrap().len(),
            logical_name.as_ptr(),
            logical_name.len(),
            entry_path.as_ptr(),
            entry_path.len(),
            output.as_raw_handle() as isize,
            preview::MAX_ARCHIVE_EXTRACT_BYTES,
            &mut written,
            None,
        );
        assert_eq!(status, QL_OK);
        assert_eq!(written, expected.len() as u64);
        assert_eq!(source.stream_position().unwrap(), source_position);
        assert_eq!(output.stream_position().unwrap(), output_position);
        assert_eq!(fs::read(&output_path).unwrap(), expected);

        assert_eq!(
            call_archive_entry_output_handle(
                source.as_raw_handle() as isize,
                source.metadata().unwrap().len(),
                logical_name.as_ptr(),
                logical_name.len(),
                entry_path.as_ptr(),
                entry_path.len(),
                output.as_raw_handle() as isize,
                preview::MAX_ARCHIVE_EXTRACT_BYTES,
                std::ptr::null_mut(),
                None,
            ),
            QL_ERROR_INVALID_ARGUMENT
        );
        assert_eq!(source.stream_position().unwrap(), source_position);
        assert_eq!(output.stream_position().unwrap(), output_position);

        drop(output);
        drop(source);
        let _ = fs::remove_file(output_path);
        let _ = fs::remove_file(source_path);
    }

    #[test]
    fn archive_entry_output_handle_rejects_invalid_outputs_limits_and_cancellation() {
        let expected = vec![0x5au8; 256 * 1024];
        let bytes = zip_bytes(&[("payload.bin", &expected)]);
        let (source_path, source) = create_input("bin", &bytes);
        let logical_name = b"payload.zip";
        let entry_path = b"payload.bin";
        let source_handle = source.as_raw_handle() as isize;
        let source_length = source.metadata().unwrap().len();
        let mut written = u64::MAX;

        assert_eq!(
            call_archive_entry_output_handle(
                source_handle,
                source_length,
                logical_name.as_ptr(),
                logical_name.len(),
                entry_path.as_ptr(),
                entry_path.len(),
                0,
                preview::MAX_ARCHIVE_EXTRACT_BYTES,
                &mut written,
                None,
            ),
            QL_ERROR_INVALID_HANDLE
        );
        assert_eq!(written, 0);

        written = u64::MAX;
        assert_eq!(
            call_archive_entry_output_handle(
                source_handle,
                source_length,
                logical_name.as_ptr(),
                logical_name.len(),
                entry_path.as_ptr(),
                entry_path.len(),
                source_handle,
                preview::MAX_ARCHIVE_EXTRACT_BYTES,
                &mut written,
                None,
            ),
            QL_ERROR_INVALID_ARGUMENT
        );
        assert_eq!(written, 0);

        // SAFETY: This returns a borrowed pseudo-handle; validation rejects it as a non-file.
        let thread = unsafe { windows::Win32::System::Threading::GetCurrentThread() };
        written = u64::MAX;
        assert_eq!(
            call_archive_entry_output_handle(
                source_handle,
                source_length,
                logical_name.as_ptr(),
                logical_name.len(),
                entry_path.as_ptr(),
                entry_path.len(),
                thread.0 as isize,
                preview::MAX_ARCHIVE_EXTRACT_BYTES,
                &mut written,
                None,
            ),
            QL_ERROR_INVALID_HANDLE
        );
        assert_eq!(written, 0);

        let (nonzero_path, nonzero_output) = create_output("bin", b"x");
        written = u64::MAX;
        assert_eq!(
            call_archive_entry_output_handle(
                source_handle,
                source_length,
                logical_name.as_ptr(),
                logical_name.len(),
                entry_path.as_ptr(),
                entry_path.len(),
                nonzero_output.as_raw_handle() as isize,
                preview::MAX_ARCHIVE_EXTRACT_BYTES,
                &mut written,
                None,
            ),
            QL_ERROR_LENGTH_MISMATCH
        );
        assert_eq!(written, 0);
        assert_eq!(nonzero_output.metadata().unwrap().len(), 1);

        let (small_path, mut small_output) = create_output("bin", &[]);
        small_output.seek(SeekFrom::Start(17)).unwrap();
        written = u64::MAX;
        assert_eq!(
            call_archive_entry_output_handle(
                source_handle,
                source_length,
                logical_name.as_ptr(),
                logical_name.len(),
                entry_path.as_ptr(),
                entry_path.len(),
                small_output.as_raw_handle() as isize,
                1024,
                &mut written,
                None,
            ),
            QL_ERROR_LIMIT_EXCEEDED
        );
        assert_eq!(written, 0);
        assert_eq!(small_output.metadata().unwrap().len(), 0);

        written = u64::MAX;
        assert_eq!(
            call_archive_entry_output_handle(
                source_handle,
                source_length,
                logical_name.as_ptr(),
                logical_name.len(),
                entry_path.as_ptr(),
                entry_path.len(),
                small_output.as_raw_handle() as isize,
                preview::MAX_ARCHIVE_EXTRACT_BYTES + 1,
                &mut written,
                None,
            ),
            QL_ERROR_INVALID_ARGUMENT
        );
        assert_eq!(written, 0);

        ARCHIVE_OUTPUT_CANCEL_POLLS.store(0, Ordering::SeqCst);
        written = u64::MAX;
        assert_eq!(
            call_archive_entry_output_handle(
                source_handle,
                source_length,
                logical_name.as_ptr(),
                logical_name.len(),
                entry_path.as_ptr(),
                entry_path.len(),
                small_output.as_raw_handle() as isize,
                preview::MAX_ARCHIVE_EXTRACT_BYTES,
                &mut written,
                Some(cancel_archive_output_after_validation),
            ),
            QL_ERROR_CANCELLED
        );
        assert_eq!(written, 0);
        assert_eq!(small_output.metadata().unwrap().len(), 0);

        assert_eq!(small_output.stream_position().unwrap(), 17);
        drop(small_output);
        drop(nonzero_output);
        drop(source);
        let _ = fs::remove_file(small_path);
        let _ = fs::remove_file(nonzero_path);
        let _ = fs::remove_file(source_path);
    }

    #[test]
    fn ebook_handle_renders_epub_fb2_and_binary_metadata_from_reader() {
        let epub = valid_epub_bytes();
        let (epub_path, mut epub_file) = create_input("bin", &epub);
        epub_file
            .seek(SeekFrom::Start(13))
            .expect("position EPUB handle");
        let epub_position = epub_file.stream_position().unwrap();
        let epub_json =
            preview_json_with(call_ebook_handle, &epub_file, r"C:\missing\renamed.epub");
        assert_eq!(epub_json["kind"], "ebook");
        assert_eq!(epub_json["title"], "Handle Book - epub");
        assert!(epub_json["text"]
            .as_str()
            .unwrap()
            .contains("Handle Chapter"));
        assert!(epub_json["text"]
            .as_str()
            .unwrap()
            .contains("Reader content."));
        assert_eq!(epub_file.stream_position().unwrap(), epub_position);

        let fb2 = br#"<?xml version="1.0"?><FictionBook><description><title-info><book-title>Handle FB2</book-title><lang>en</lang></title-info></description><body><section><title><p>Chapter One</p></title><p>FB2 reader text.</p></section></body></FictionBook>"#;
        let (fb2_path, fb2_file) = create_input("bin", fb2);
        let fb2_json = preview_json_with(call_ebook_handle, &fb2_file, r"C:\missing\logical.fb2");
        assert_eq!(fb2_json["kind"], "ebook");
        assert_eq!(fb2_json["title"], "Handle FB2 - fb2");
        assert!(fb2_json["text"]
            .as_str()
            .unwrap()
            .contains("FB2 reader text."));

        let (binary_path, binary_file) = create_input("bin", b"binary ebook");
        let binary_json =
            preview_json_with(call_ebook_handle, &binary_file, r"C:\missing\logical.mobi");
        assert_eq!(binary_json["kind"], "ebook");
        assert_eq!(binary_json["title"], "logical.mobi - ebook");
        assert!(binary_json["text"].as_str().unwrap().contains("Size: 12"));

        drop(epub_file);
        drop(fb2_file);
        drop(binary_file);
        let _ = fs::remove_file(epub_path);
        let _ = fs::remove_file(fb2_path);
        let _ = fs::remove_file(binary_path);
    }

    #[test]
    fn ebook_handle_missing_opf_falls_back_to_same_zip_and_malformed_is_stable() {
        let fallback = zip_bytes(&[
            (
                "META-INF/container.xml",
                br#"<container><rootfiles><rootfile full-path="missing.opf"/></rootfiles></container>"#,
            ),
            ("notes.txt", b"archive fallback"),
        ]);
        let (fallback_path, fallback_file) = create_input("bin", &fallback);
        let json = preview_json_with(
            call_ebook_handle,
            &fallback_file,
            r"C:\missing\fallback.epub",
        );
        assert_eq!(json["kind"], "archive");
        assert_eq!(json["listing"]["listingKind"], "archive");
        assert_eq!(json["listing"]["rootPath"], "");
        assert_eq!(json["listing"]["canPreviewEntries"], true);
        assert!(json["listing"]["items"]
            .as_array()
            .unwrap()
            .iter()
            .any(|item| item["path"] == "notes.txt"));

        let unusable = zip_bytes(&[
            (
                "META-INF/container.xml",
                br#"<container><rootfiles><rootfile full-path="content.opf"/></rootfiles></container>"#,
            ),
            ("content.opf", b"<package><manifest>"),
            ("fallback.txt", b"invalid OPF fallback"),
        ]);
        let (unusable_path, unusable_file) = create_input("bin", &unusable);
        let unusable_json = preview_json_with(
            call_ebook_handle,
            &unusable_file,
            r"C:\missing\unusable.epub",
        );
        assert_eq!(unusable_json["kind"], "archive");
        assert_eq!(unusable_json["listing"]["canPreviewEntries"], true);
        assert!(unusable_json["listing"]["items"]
            .as_array()
            .unwrap()
            .iter()
            .any(|item| item["path"] == "fallback.txt"));

        let (malformed_path, malformed_file) = create_input("bin", b"not an EPUB");
        let logical_name = b"broken.epub";
        let mut required = usize::MAX;
        let status = call_ebook_handle(
            malformed_file.as_raw_handle() as isize,
            malformed_file.metadata().unwrap().len(),
            logical_name.as_ptr(),
            logical_name.len(),
            std::ptr::null_mut(),
            0,
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_MALFORMED);
        assert_eq!(required, 0);

        drop(fallback_file);
        drop(unusable_file);
        drop(malformed_file);
        let _ = fs::remove_file(fallback_path);
        let _ = fs::remove_file(unusable_path);
        let _ = fs::remove_file(malformed_path);
    }

    #[test]
    fn ebook_handle_rejects_sparse_input_over_limit() {
        let (path, read_only) = create_input("bin", &[]);
        drop(read_only);
        let writer = fs::OpenOptions::new()
            .write(true)
            .open(&path)
            .expect("open sparse ebook");
        writer
            .set_len(preview::MAX_EBOOK_HANDLE_INPUT_BYTES + 1)
            .expect("create sparse oversized ebook");
        drop(writer);
        let file = fs::File::open(&path).expect("open sparse ebook for reading");
        let logical_name = b"oversized.mobi";
        let mut required = usize::MAX;
        let status = call_ebook_handle(
            file.as_raw_handle() as isize,
            file.metadata().unwrap().len(),
            logical_name.as_ptr(),
            logical_name.len(),
            std::ptr::null_mut(),
            0,
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_LIMIT_EXCEEDED);
        assert_eq!(required, 0);

        drop(file);
        let _ = fs::remove_file(path);
    }

    #[test]
    fn sqlite_handle_preview_uses_optional_handles_without_moving_caller_positions() {
        let mut database = vec![0u8; 512];
        database[0..16].copy_from_slice(b"SQLite format 3\0");
        database[16..18].copy_from_slice(&512u16.to_be_bytes());
        database[18] = 2;
        database[19] = 2;
        database[21] = 64;
        database[22] = 32;
        database[23] = 32;
        database[28..32].copy_from_slice(&1u32.to_be_bytes());
        database[44..48].copy_from_slice(&4u32.to_be_bytes());
        database[56..60].copy_from_slice(&1u32.to_be_bytes());
        database[60..64].copy_from_slice(&17u32.to_be_bytes());
        database[100] = 0x0D;
        database[105..107].copy_from_slice(&512u16.to_be_bytes());

        let (main_path, mut main) = create_input("bin", &database);
        let (wal_path, mut wal) = create_input("bin", &[]);
        let (shm_path, mut shm) = create_input("bin", &[0u8; 48]);
        main.seek(SeekFrom::Start(9)).unwrap();
        wal.seek(SeekFrom::Start(0)).unwrap();
        shm.seek(SeekFrom::Start(13)).unwrap();
        let positions = (
            main.stream_position().unwrap(),
            wal.stream_position().unwrap(),
            shm.stream_position().unwrap(),
        );
        let logical_name = br"C:\missing\renamed.sqlite";
        let mut required = usize::MAX;

        let status = call_sqlite_handles(
            main.as_raw_handle() as isize,
            main.metadata().unwrap().len(),
            wal.as_raw_handle() as isize,
            0,
            shm.as_raw_handle() as isize,
            shm.metadata().unwrap().len(),
            logical_name.as_ptr(),
            logical_name.len(),
            std::ptr::null_mut(),
            0,
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_BUFFER_TOO_SMALL);
        assert!(required > 0);
        assert_eq!(
            positions,
            (
                main.stream_position().unwrap(),
                wal.stream_position().unwrap(),
                shm.stream_position().unwrap(),
            )
        );

        let mut output = vec![0u8; required];
        let status = call_sqlite_handles(
            main.as_raw_handle() as isize,
            main.metadata().unwrap().len(),
            wal.as_raw_handle() as isize,
            0,
            shm.as_raw_handle() as isize,
            shm.metadata().unwrap().len(),
            logical_name.as_ptr(),
            logical_name.len(),
            output.as_mut_ptr(),
            output.len(),
            &mut required,
            None,
        );
        assert_eq!(status, QL_OK);
        let json: serde_json::Value = serde_json::from_slice(&output[..required]).unwrap();
        assert_eq!(json["kind"], "database");
        assert!(json["title"]
            .as_str()
            .unwrap()
            .starts_with("renamed.sqlite"));
        let text = json["text"].as_str().unwrap();
        assert!(text.contains("User version: 17"));
        assert!(text.contains("WAL HANDLE: empty"));
        assert!(text.contains("SHM HANDLE: diagnostic only"));
        assert_eq!(
            positions,
            (
                main.stream_position().unwrap(),
                wal.stream_position().unwrap(),
                shm.stream_position().unwrap(),
            )
        );

        drop(main);
        drop(wal);
        drop(shm);
        let _ = fs::remove_file(main_path);
        let _ = fs::remove_file(wal_path);
        let _ = fs::remove_file(shm_path);
    }

    #[test]
    fn sqlite_handle_preview_validates_optional_tuples_and_limits() {
        let mut database = vec![0u8; 512];
        database[0..16].copy_from_slice(b"SQLite format 3\0");
        database[16..18].copy_from_slice(&512u16.to_be_bytes());
        let (path, main) = create_input("sqlite", &database);
        let (wal_path, wal) = create_input("wal", &[0x37]);
        let logical_name = b"bounded.sqlite";
        let mut required = usize::MAX;

        let status = call_sqlite_handles(
            main.as_raw_handle() as isize,
            main.metadata().unwrap().len(),
            0,
            1,
            0,
            0,
            logical_name.as_ptr(),
            logical_name.len(),
            std::ptr::null_mut(),
            0,
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_INVALID_ARGUMENT);
        assert_eq!(required, 0);

        let status = call_sqlite_handles(
            main.as_raw_handle() as isize,
            main.metadata().unwrap().len(),
            main.as_raw_handle() as isize,
            preview::MAX_SQLITE_WAL_BYTES + 1,
            0,
            0,
            logical_name.as_ptr(),
            logical_name.len(),
            std::ptr::null_mut(),
            0,
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_LIMIT_EXCEEDED);
        assert_eq!(required, 0);

        let status = call_sqlite_handles(
            main.as_raw_handle() as isize,
            main.metadata().unwrap().len(),
            wal.as_raw_handle() as isize,
            wal.metadata().unwrap().len() + 1,
            0,
            0,
            logical_name.as_ptr(),
            logical_name.len(),
            std::ptr::null_mut(),
            0,
            &mut required,
            None,
        );
        assert_eq!(status, QL_ERROR_LENGTH_MISMATCH);
        assert_eq!(required, 0);

        let status = call_sqlite_handles(
            0,
            0,
            0,
            0,
            0,
            0,
            logical_name.as_ptr(),
            logical_name.len(),
            std::ptr::null_mut(),
            0,
            &mut required,
            Some(always_cancel),
        );
        assert_eq!(status, QL_ERROR_CANCELLED);
        assert_eq!(required, 0);

        drop(main);
        drop(wal);
        let _ = fs::remove_file(path);
        let _ = fs::remove_file(wal_path);
    }
}
