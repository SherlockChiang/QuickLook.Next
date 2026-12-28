//! The files selected in an Open, Save or folder dialog of any program.
//!
//! Such a dialog is not among the Shell windows, and its view cannot be reached from another
//! process. Its address bar tells the folder, and UI Automation tells the names of the selected
//! items. Nothing is injected, and a place whose items have no certain path has no selection:
//! search results, Home, libraries and the dialogs from before Windows Vista.

use std::path::{Path, PathBuf};
use std::time::{Duration, Instant};

use crate::{ShellNeighbor, ShellSelection};
use windows::core::{w, BOOL, BSTR, GUID, PCWSTR};
use windows::Win32::Foundation::{HWND, LPARAM, WPARAM};
use windows::Win32::Storage::FileSystem::{
    FindClose, FindFirstFileW, FindNextFileW, FILE_FLAGS_AND_ATTRIBUTES, WIN32_FIND_DATAW,
};
use windows::Win32::System::Com::{CoCreateInstance, CoTaskMemFree, CLSCTX_INPROC_SERVER};
use windows::Win32::System::Variant::VARIANT;
use windows::Win32::UI::Accessibility::{
    CUIAutomation8, IUIAutomation2, IUIAutomationElement, IUIAutomationItemContainerPattern,
    IUIAutomationScrollPattern, IUIAutomationSelectionItemPattern, IUIAutomationValuePattern,
    IUIAutomationVirtualizedItemPattern, ScrollAmount_NoAmount, ScrollAmount_SmallDecrement,
    TreeScope_Children, TreeScope_Descendants, UIA_AutomationIdPropertyId,
    UIA_ControlTypePropertyId, UIA_ItemContainerPatternId, UIA_ListItemControlTypeId,
    UIA_NamePropertyId, UIA_ScrollPatternId, UIA_SelectionItemIsSelectedPropertyId,
    UIA_SelectionItemPatternId, UIA_ValuePatternId, UIA_VirtualizedItemPatternId, UIA_PROPERTY_ID,
};
use windows::Win32::UI::Shell::{
    FOLDERID_Desktop, FOLDERID_Documents, FOLDERID_Downloads, FOLDERID_Music, FOLDERID_Pictures,
    FOLDERID_Profile, FOLDERID_PublicDesktop, FOLDERID_SkyDrive, FOLDERID_Videos, IShellItem,
    SHGetFileInfoW, SHGetKnownFolderItem, KF_FLAG_DEFAULT, SHFILEINFOW, SHGFI_DISPLAYNAME,
    SHGFI_FLAGS, SHGFI_TYPENAME, SHGFI_USEFILEATTRIBUTES, SIGDN, SIGDN_FILESYSPATH,
    SIGDN_NORMALDISPLAY,
};
use windows::Win32::UI::WindowsAndMessaging::{
    EnumChildWindows, FindWindowExW, GetClassNameW, GetParent, IsWindowVisible,
    SendMessageTimeoutW, SMTO_ABORTIFHUNG, WM_GETTEXT,
};

const DIALOG_CLASS: &str = "#32770";
const VIEW_CLASS: &str = "SHELLDLL_DefView";
const BREADCRUMB_CLASS: &str = "Breadcrumb Parent";
const MAX_SELECTED: usize = 512;
/// Files that a name without its extension may stand for.
const MAX_SAME_NAME: usize = 16;
const MAX_ADDRESS_UNITS: usize = 32_768;
const MAX_NAME_UNITS: usize = 255;
const MAX_ITEMS: usize = 20_000;
/// How long one question to the other program may take.
const ANSWER_MILLISECONDS: u32 = 400;
/// How long items may take to appear before the view is scrolled further.
const SCROLL_TIME: Duration = Duration::from_millis(40);

/// The folders whose name the address bar shows instead of their path.
const NAMED_FOLDERS: [GUID; 8] = [
    FOLDERID_Desktop,
    FOLDERID_Downloads,
    FOLDERID_Documents,
    FOLDERID_Pictures,
    FOLDERID_Music,
    FOLDERID_Videos,
    FOLDERID_Profile,
    FOLDERID_SkyDrive,
];

/// Cheap enough for the keyboard hook. Other dialogs have the class too, but not this child.
pub fn is_file_dialog(window: HWND, class_name: &str) -> bool {
    class_name == DIALOG_CLASS
        // SAFETY: The class name is static and terminated; Win32 validates the borrowed HWND.
        && unsafe { FindWindowExW(Some(window), None, w!("DUIViewWndClassName"), PCWSTR::null()) }
            .is_ok()
}

/// Whether this window is the list of files itself. A name that is edited in the list is not.
pub fn is_file_list(window: HWND) -> bool {
    class_of(window) == "DirectUIHWND"
        // SAFETY: Win32 validates the borrowed HWND and returns one by value.
        && unsafe { GetParent(window) }.is_ok_and(|parent| class_of(parent) == VIEW_CLASS)
}

fn class_of(window: HWND) -> String {
    let mut name = [0u16; 64];
    // SAFETY: Win32 receives the bounded mutable array and does not retain it.
    let length = unsafe { GetClassNameW(window, &mut name) }.max(0) as usize;
    String::from_utf16_lossy(&name[..length])
}

/// An open dialog that shows a folder of the file system.
pub struct FileDialog {
    pub view: HWND,
    /// Two for the desktop, which also shows what is there for all users.
    folders: Vec<PathBuf>,
    automation: IUIAutomation2,
    list: IUIAutomationElement,
}

impl FileDialog {
    /// The caller runs on an initialized COM thread and checked `is_file_dialog`.
    pub fn open(window: HWND) -> Option<Self> {
        let mut parts = Parts::default();
        // SAFETY: The callback runs only during this call, which `parts` outlives.
        let _ = unsafe {
            EnumChildWindows(
                Some(window),
                Some(collect_part),
                LPARAM(&raw mut parts as isize),
            )
        };
        let folders =
            parse_address(&window_text(parts.address?)?).and_then(|address| match address {
                Address::Path(path) => Some(vec![path]),
                Address::Name(name) => named_folders(&name),
            })?;
        let view = parts.view?;
        // SAFETY: COM is initialized. The interfaces are owned and stay on this thread. The class
        // name is static and terminated, and the HWNDs are borrowed for synchronous calls.
        unsafe {
            let list = FindWindowExW(Some(view), None, w!("DirectUIHWND"), PCWSTR::null()).ok()?;
            let automation: IUIAutomation2 =
                CoCreateInstance(&CUIAutomation8, None, CLSCTX_INPROC_SERVER).ok()?;
            automation.SetConnectionTimeout(ANSWER_MILLISECONDS).ok()?;
            automation.SetTransactionTimeout(ANSWER_MILLISECONDS).ok()?;
            // Selecting an item would otherwise bring the dialog in front of the preview.
            automation.SetAutoSetFocus(false).ok()?;
            let list = automation.ElementFromHandle(list).ok()?;
            Some(Self {
                view,
                folders,
                automation,
                list,
            })
        }
    }

    pub fn selection(&self, deadline: Instant) -> ShellSelection {
        let mut selection = ShellSelection::default();
        for (place, item) in self.selected_items().enumerate() {
            if place == MAX_SELECTED || Instant::now() >= deadline {
                selection.partial = true;
                break;
            }
            let files = self.files_of(&item);
            // SAFETY: The element is owned and stays on this thread.
            let focus = unsafe { item.CurrentHasKeyboardFocus() };
            if focus.is_ok_and(|focus| focus.as_bool()) {
                selection.first = selection.paths.len();
            }
            selection.partial |= files.is_empty();
            for file in files {
                if !selection.paths.contains(&file) {
                    selection.paths.push(file);
                }
            }
        }
        selection.partial &= !selection.paths.is_empty();
        if selection.first >= selection.paths.len() {
            selection.first = 0;
        }
        selection
    }

    /// The next item in the order of the view that `accepts`, starting over at the end. It is
    /// selected, unless this only looks.
    pub fn neighbor(
        &self,
        path: &str,
        step: i32,
        accepts: impl Fn(&str) -> bool,
        looks_only: bool,
        still_current: impl Fn() -> bool,
    ) -> ShellNeighbor {
        let Some(shown) = self.item_of(path) else {
            return ShellNeighbor::Unavailable;
        };
        if !looks_only {
            // Brings its surroundings into the list, which does not know what is before the view.
            let _ = select(&shown);
        }
        let mut current = shown;
        for _ in 0..MAX_ITEMS {
            let next = if step > 0 {
                self.item_after(&current)
            } else {
                self.item_before(&current, looks_only, &still_current)
            };
            let Some(next) = next.filter(|_| still_current()) else {
                return ShellNeighbor::Unavailable;
            };
            let mut files = self.files_of(&next);
            if matches!(&files[..], [file] if same_path(Path::new(file), Path::new(path))) {
                return ShellNeighbor::None;
            }
            files.retain(|file| accepts(file));
            match files.len() {
                0 => {}
                1 => {
                    if !looks_only && select(&next).is_err() {
                        return ShellNeighbor::Unavailable;
                    }
                    return ShellNeighbor::Found(files.remove(0));
                }
                // Which of the files with this name comes next is not known.
                _ => return ShellNeighbor::Unavailable,
            }
            current = next;
        }
        ShellNeighbor::Unavailable
    }

    pub fn select(&self, path: &str) {
        if let Some(item) = self.item_of(path) {
            let _ = select(&item);
        }
    }

    /// In the order of the view, with those outside of it.
    fn selected_items(&self) -> impl Iterator<Item = IUIAutomationElement> + '_ {
        let selected = VARIANT::from(true);
        let mut last = None;
        std::iter::from_fn(move || {
            let property = UIA_SelectionItemIsSelectedPropertyId;
            last = self.find_item(last.as_ref(), property, &selected);
            last.clone()
        })
    }

    /// The files an item may stand for: one, unless its extension is hidden and others have the
    /// same name and type.
    fn files_of(&self, item: &IUIAutomationElement) -> Vec<String> {
        // SAFETY: The element is owned and stays on this thread.
        let Ok(name) = (unsafe { item.CurrentName() }) else {
            return Vec::new();
        };
        let name = name.to_string();
        let shown_as = |path: &Path, attributes| file_info(path, attributes, SHGFI_DISPLAYNAME);
        let mut files = Vec::new();
        for folder in &self.folders {
            files.extend(files_named(folder, &name, shown_as));
        }
        if files.len() > 1 {
            if let Some(kind) = self.type_of(item) {
                let same: Vec<_> = files
                    .iter()
                    .filter(|file| {
                        file_info(&file.path, file.attributes, SHGFI_TYPENAME).as_ref()
                            == Some(&kind)
                    })
                    .cloned()
                    .collect();
                if !same.is_empty() {
                    files = same;
                }
            }
        }
        files
            .into_iter()
            .filter_map(|file| file.path.into_os_string().into_string().ok())
            .collect()
    }

    /// What the column says that only some views have.
    fn type_of(&self, item: &IUIAutomationElement) -> Option<String> {
        // SAFETY: The interfaces are owned and stay on this thread; the variant outlives the call.
        unsafe {
            let id = VARIANT::from(BSTR::from("System.ItemTypeText"));
            let condition = self
                .automation
                .CreatePropertyCondition(UIA_AutomationIdPropertyId, &id)
                .ok()?;
            let kind = item
                .FindFirst(TreeScope_Children, &condition)
                .ok()?
                .GetCurrentPatternAs::<IUIAutomationValuePattern>(UIA_ValuePatternId)
                .ok()?
                .CurrentValue()
                .ok()?
                .to_string();
            (!kind.is_empty()).then_some(kind)
        }
    }

    /// The item of a file. Several items have the same name when their extensions are hidden.
    fn item_of(&self, path: &str) -> Option<IUIAutomationElement> {
        let path = Path::new(path);
        let parent = path.parent()?;
        // The dialog may have gone to another folder.
        if !self.folders.iter().any(|folder| same_path(parent, folder)) {
            return None;
        }
        let is_shown_by = |item: &IUIAutomationElement| matches!(&self.files_of(item)[..], [file] if same_path(Path::new(file), path));
        if let Some(item) = self.selected_items().next().filter(&is_shown_by) {
            return Some(item);
        }
        let name = file_info(path, attributes_of(path)?, SHGFI_DISPLAYNAME)?;
        let name = VARIANT::from(BSTR::from(name.as_str()));
        let mut last = None;
        for _ in 0..MAX_SAME_NAME {
            let item = self.find_item(last.as_ref(), UIA_NamePropertyId, &name)?;
            if is_shown_by(&item) {
                return Some(item);
            }
            last = Some(item);
        }
        None
    }

    /// The first item after another one, or of all, in the order of the view with its groups. It
    /// may be outside of the view.
    fn find_item(
        &self,
        after: Option<&IUIAutomationElement>,
        property: UIA_PROPERTY_ID,
        value: &VARIANT,
    ) -> Option<IUIAutomationElement> {
        // SAFETY: The interfaces are owned and stay on this thread; the variant outlives the call.
        // No item is an error.
        unsafe {
            self.list
                .GetCurrentPatternAs::<IUIAutomationItemContainerPattern>(
                    UIA_ItemContainerPatternId,
                )
                .ok()?
                .FindItemByProperty(after, property, value)
                .ok()
        }
    }

    fn item_following(&self, item: Option<&IUIAutomationElement>) -> Option<IUIAutomationElement> {
        self.find_item(item, UIA_PROPERTY_ID(0), &VARIANT::default())
    }

    /// The first item comes after the last.
    fn item_after(&self, item: &IUIAutomationElement) -> Option<IUIAutomationElement> {
        self.item_following(Some(item))
            .or_else(|| self.item_following(None))
    }

    /// The last item comes before the first. Only items in the view can be found backwards, so it
    /// is scrolled there.
    fn item_before(
        &self,
        item: &IUIAutomationElement,
        looks_only: bool,
        still_current: impl Fn() -> bool,
    ) -> Option<IUIAutomationElement> {
        let first = self
            .item_following(None)
            .is_some_and(|first| self.is_same(&first, item));
        let mut wait = Instant::now();
        while still_current() {
            let known = self.items_in_view();
            let place = if first {
                known.len()
            } else {
                known
                    .iter()
                    .position(|known| self.is_same(known, item))
                    .unwrap_or(known.len())
            };
            if let Some(before) = place.checked_sub(1).map(|place| &known[place]) {
                // Items that have been in the view stay known, so there may be a gap.
                let follower = self.item_following(Some(before));
                if follower.map_or(first, |follower| !first && self.is_same(&follower, item)) {
                    return Some(before.clone());
                }
            }
            if looks_only {
                return None;
            }
            if Instant::now() >= wait {
                self.scroll_back(first)?;
                wait = Instant::now() + SCROLL_TIME;
            }
            std::thread::sleep(Duration::from_millis(5));
        }
        None
    }

    fn items_in_view(&self) -> Vec<IUIAutomationElement> {
        // SAFETY: The interfaces are owned and stay on this thread, the variant outlives the call,
        // and indices are below the length.
        unsafe {
            let kind = VARIANT::from(UIA_ListItemControlTypeId.0);
            let Ok(items) = self
                .automation
                .CreatePropertyCondition(UIA_ControlTypePropertyId, &kind)
                .and_then(|condition| self.list.FindAll(TreeScope_Descendants, &condition))
            else {
                return Vec::new();
            };
            (0..items.Length().unwrap_or(0))
                .filter_map(|index| items.GetElement(index).ok())
                .collect()
        }
    }

    fn is_same(&self, left: &IUIAutomationElement, right: &IUIAutomationElement) -> bool {
        // SAFETY: The elements are owned and stay on this thread.
        unsafe { self.automation.CompareElements(left, right) }.is_ok_and(|same| same.as_bool())
    }

    /// By a few items, or to the end.
    fn scroll_back(&self, to_end: bool) -> Option<()> {
        // SAFETY: The interfaces are owned and stay on this thread.
        unsafe {
            let scroll: IUIAutomationScrollPattern =
                self.list.GetCurrentPatternAs(UIA_ScrollPatternId).ok()?;
            // Some views only scroll sideways.
            let down = scroll.CurrentVerticallyScrollable().ok()?.as_bool();
            if to_end {
                // -1 leaves the other direction alone.
                let (across, down) = if down { (-1.0, 100.0) } else { (100.0, -1.0) };
                scroll.SetScrollPercent(across, down)
            } else if down {
                scroll.Scroll(ScrollAmount_NoAmount, ScrollAmount_SmallDecrement)
            } else {
                scroll.Scroll(ScrollAmount_SmallDecrement, ScrollAmount_NoAmount)
            }
            .ok()
        }
    }
}

fn select(item: &IUIAutomationElement) -> windows::core::Result<()> {
    // SAFETY: The interfaces are owned and stay on this thread.
    unsafe {
        if let Ok(outside) = item.GetCurrentPatternAs::<IUIAutomationVirtualizedItemPattern>(
            UIA_VirtualizedItemPatternId,
        ) {
            outside.Realize()?;
        }
        item.GetCurrentPatternAs::<IUIAutomationSelectionItemPattern>(UIA_SelectionItemPatternId)?
            .Select()
    }
}

#[derive(Default)]
struct Parts {
    view: Option<HWND>,
    address: Option<HWND>,
}

unsafe extern "system" fn collect_part(window: HWND, parts: LPARAM) -> BOOL {
    // SAFETY: `open` passes its live local, which nothing else uses during the enumeration.
    let parts = unsafe { &mut *(parts.0 as *mut Parts) };
    // SAFETY: The class name is static and terminated; the HWNDs are borrowed.
    unsafe {
        match class_of(window).as_str() {
            VIEW_CLASS if IsWindowVisible(window).as_bool() => parts.view = Some(window),
            BREADCRUMB_CLASS => {
                parts.address =
                    FindWindowExW(Some(window), None, w!("ToolbarWindow32"), PCWSTR::null()).ok();
            }
            _ => {}
        }
    }
    (parts.view.is_none() || parts.address.is_none()).into()
}

fn window_text(window: HWND) -> Option<String> {
    let mut text = vec![0u16; MAX_ADDRESS_UNITS];
    let mut length = 0;
    // SAFETY: Windows marshals WM_GETTEXT and writes at most the given number of units into the
    // buffer, which outlives this synchronous call.
    let answered = unsafe {
        SendMessageTimeoutW(
            window,
            WM_GETTEXT,
            WPARAM(text.len()),
            LPARAM(text.as_mut_ptr() as isize),
            SMTO_ABORTIFHUNG,
            ANSWER_MILLISECONDS,
            Some(&mut length),
        )
    };
    (answered.0 != 0 && (1..text.len()).contains(&length))
        .then(|| String::from_utf16_lossy(&text[..length]))
}

#[derive(Debug, PartialEq)]
enum Address {
    Path(PathBuf),
    Name(String),
}

/// Reads "Address: C:\Photos" or "Address: Downloads". The first word depends on the language.
fn parse_address(text: &str) -> Option<Address> {
    let text: String = text
        .chars()
        .filter(|character| !matches!(character, '\u{200e}' | '\u{200f}' | '\u{202a}'..='\u{202e}'))
        .collect();
    if text.contains(|character: char| character.is_control()) {
        return None;
    }
    let bytes = text.as_bytes();
    let path = (0..bytes.len()).find(|&index| {
        let starts = index == 0 || !bytes[index - 1].is_ascii_alphanumeric();
        let drive = bytes[index].is_ascii_alphabetic() && bytes[index + 1..].starts_with(b":\\");
        // Not \\?\ or \\.\, which name devices.
        let share = bytes[index..].starts_with(b"\\\\")
            && text[index + 2..].starts_with(|first: char| first.is_alphanumeric());
        starts && (drive || share)
    });
    if let Some(start) = path {
        // Only a label comes before the path. A search may name the folder it looks in.
        let label = text[..start].trim_end();
        let label = label.strip_suffix([':', '\u{ff1a}']).unwrap_or(label);
        return (!label.contains([':', '\u{ff1a}', '\\', '/']))
            .then(|| Address::Path(PathBuf::from(text[start..].trim_end())));
    }
    let name = text
        .split_once([':', '\u{ff1a}'])
        .map_or(text.as_str(), |(_, name)| name)
        .trim();
    // "Libraries\Pictures" is several folders, and "search-ms:..." is none.
    (!name.is_empty() && !name.contains([':', '\\', '/'])).then(|| Address::Name(name.to_owned()))
}

fn named_folders(name: &str) -> Option<Vec<PathBuf>> {
    NAMED_FOLDERS.iter().find_map(|id| {
        let item = known_folder(id)?;
        if display_name(&item, SIGDN_NORMALDISPLAY)? != name {
            return None;
        }
        let mut folders = vec![display_name(&item, SIGDN_FILESYSPATH)?.into()];
        if *id == FOLDERID_Desktop {
            let shared = known_folder(&FOLDERID_PublicDesktop)
                .and_then(|item| display_name(&item, SIGDN_FILESYSPATH));
            folders.extend(shared.map(PathBuf::from));
        }
        Some(folders)
    })
}

fn known_folder(id: &GUID) -> Option<IShellItem> {
    // SAFETY: The identifier is static, and the owned item stays on this COM thread.
    unsafe { SHGetKnownFolderItem(id, KF_FLAG_DEFAULT, None) }.ok()
}

fn display_name(item: &IShellItem, form: SIGDN) -> Option<String> {
    // SAFETY: The Shell returns an owned, terminated string, which is copied and then released.
    unsafe {
        let name = item.GetDisplayName(form).ok()?;
        let copy = name.to_string().ok();
        CoTaskMemFree(Some(name.0.cast()));
        copy
    }
}

#[derive(Clone)]
struct NamedFile {
    path: PathBuf,
    attributes: u32,
}

/// The files of a folder that the Shell shows under this name, with or without an extension.
fn files_named(
    folder: &Path,
    name: &str,
    shown_as: impl Fn(&Path, u32) -> Option<String>,
) -> Vec<NamedFile> {
    let mut files = Vec::new();
    if name.is_empty()
        || name.encode_utf16().count() > MAX_NAME_UNITS
        || name
            .contains(|character: char| character.is_control() || "\\/:*?\"<>|".contains(character))
    {
        return files;
    }
    let Some(folder_text) = folder.to_str() else {
        return files;
    };
    let pattern: Vec<u16> = format!("{}\\{name}*", folder_text.trim_end_matches('\\'))
        .encode_utf16()
        .chain([0])
        .collect();
    let mut found = WIN32_FIND_DATAW::default();
    // SAFETY: The pattern is terminated and `found` is a writable local. The handle is closed below.
    let Ok(search) = (unsafe { FindFirstFileW(PCWSTR(pattern.as_ptr()), &mut found) }) else {
        return files;
    };
    loop {
        let length = found
            .cFileName
            .iter()
            .position(|&unit| unit == 0)
            .unwrap_or(found.cFileName.len());
        if let Ok(file) = String::from_utf16(&found.cFileName[..length]) {
            let path = folder.join(&file);
            if may_be_shown_as(&file, name)
                && shown_as(&path, found.dwFileAttributes).as_deref() == Some(name)
            {
                files.push(NamedFile {
                    path,
                    attributes: found.dwFileAttributes,
                });
            }
        }
        // SAFETY: The search handle is live and `found` is a writable local.
        if files.len() == MAX_SAME_NAME || unsafe { FindNextFileW(search, &mut found) }.is_err() {
            break;
        }
    }
    // SAFETY: The handle was opened above and is closed once.
    let _ = unsafe { FindClose(search) };
    files
}

fn may_be_shown_as(file: &str, name: &str) -> bool {
    file.strip_prefix(name).is_some_and(|rest| {
        rest.is_empty()
            || rest
                .strip_prefix('.')
                .is_some_and(|extension| !extension.is_empty() && !extension.contains('.'))
    })
}

fn same_path(left: &Path, right: &Path) -> bool {
    let trimmed = |path: &Path| {
        path.to_str()
            .map(|text| text.trim_end_matches('\\').to_lowercase())
    };
    trimmed(left).is_some() && trimmed(left) == trimmed(right)
}

fn attributes_of(path: &Path) -> Option<u32> {
    use std::os::windows::fs::MetadataExt;
    // The attributes of a file that is only in the cloud are read without fetching it.
    Some(std::fs::symlink_metadata(path).ok()?.file_attributes())
}

/// What the Shell shows for a file with these attributes. The file itself is not opened.
fn file_info(path: &Path, attributes: u32, what: SHGFI_FLAGS) -> Option<String> {
    let path: Vec<u16> = path.to_str()?.encode_utf16().chain([0]).collect();
    let mut info = SHFILEINFOW::default();
    // SAFETY: The path is terminated, and `info` is a writable local of the given size.
    let answered = unsafe {
        SHGetFileInfoW(
            PCWSTR(path.as_ptr()),
            FILE_FLAGS_AND_ATTRIBUTES(attributes),
            Some(&mut info),
            size_of::<SHFILEINFOW>() as u32,
            what | SHGFI_USEFILEATTRIBUTES,
        )
    };
    let text = if what == SHGFI_TYPENAME {
        &info.szTypeName[..]
    } else {
        &info.szDisplayName[..]
    };
    let length = text.iter().position(|&unit| unit == 0)?;
    (answered != 0 && length > 0)
        .then(|| String::from_utf16(&text[..length]).ok())
        .flatten()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn path(text: &str) -> Option<Address> {
        Some(Address::Path(PathBuf::from(text)))
    }

    fn name(text: &str) -> Option<Address> {
        Some(Address::Name(text.to_owned()))
    }

    #[test]
    fn address_text_names_a_folder_in_any_language() {
        assert_eq!(
            parse_address("Address: C:\\Photos\\2026"),
            path("C:\\Photos\\2026")
        );
        assert_eq!(parse_address("地址: D:\\图片 库"), path("D:\\图片 库"));
        assert_eq!(parse_address("地址：C:\\"), path("C:\\"));
        assert_eq!(
            parse_address("Adresse : \\\\nas\\share\\a"),
            path("\\\\nas\\share\\a")
        );
        assert_eq!(parse_address("\u{200f}כתובת: \u{200e}C:\\a"), path("C:\\a"));
        assert_eq!(parse_address("Address: Downloads"), name("Downloads"));
        assert_eq!(parse_address("地址: 下载"), name("下载"));
        assert_eq!(parse_address("Downloads"), name("Downloads"));
    }

    #[test]
    fn address_text_without_a_folder_is_refused() {
        for text in [
            "",
            "Address:",
            "Address: ",
            "Address: Libraries\\Pictures",
            "Address: search-ms:displayname=Results&crumb=location:C%3A%5CPhotos",
            "Address: search-ms:displayname=Results&crumb=location:C:\\Photos",
            "Address: Libraries\\Pictures (C:\\Photos)",
            "Address: \\\\?\\C:",
            "Address: \\\\.\\pipe",
            "Address: C:\\a\nb",
        ] {
            assert_eq!(parse_address(text), None, "{text}");
        }
    }

    #[test]
    fn hidden_extensions_leave_every_file_of_that_name() {
        let folder = std::env::temp_dir().join(format!("ql-file-dialog-{}", std::process::id()));
        std::fs::create_dir_all(folder.join("photo.d")).unwrap();
        for file in [
            "photo.jpg",
            "photo.png",
            "photo.old.png",
            "photo2.png",
            "note",
            "图.png",
        ] {
            std::fs::write(folder.join(file), b"x").unwrap();
        }
        let hidden = |path: &Path, _| path.file_stem()?.to_str().map(str::to_owned);
        let shown = |path: &Path, _| path.file_name()?.to_str().map(str::to_owned);
        let names = |name: &str, shown_as: &dyn Fn(&Path, u32) -> Option<String>| {
            let mut found: Vec<_> = files_named(&folder, name, shown_as)
                .iter()
                .map(|file| shown(&file.path, 0).unwrap())
                .collect();
            found.sort();
            found
        };
        assert_eq!(
            names("photo", &hidden),
            ["photo.d", "photo.jpg", "photo.png"]
        );
        assert_eq!(names("photo.old", &hidden), ["photo.old.png"]);
        assert_eq!(names("note", &hidden), ["note"]);
        assert_eq!(names("photo.png", &shown), ["photo.png"]);
        assert_eq!(names("图.png", &shown), ["图.png"]);
        // An item that has a name of its own, or none in this folder.
        for missing in [
            "photo",
            "Photo.png",
            "gone.png",
            "",
            "*",
            "..\\photo.png",
            "a:b",
        ] {
            assert!(names(missing, &shown).is_empty(), "{missing}");
        }
        std::fs::remove_dir_all(&folder).unwrap();
    }

    #[test]
    fn folders_compare_without_case_and_last_separator() {
        assert!(same_path(Path::new("C:\\"), Path::new("c:")));
        assert!(same_path(
            Path::new("C:\\Ab\\图"),
            Path::new("c:\\aB\\图\\")
        ));
        assert!(!same_path(Path::new("C:\\a"), Path::new("C:\\ab")));
    }
}
