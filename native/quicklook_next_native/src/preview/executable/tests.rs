use std::io::Cursor;

use super::{render_executable_reader, ReaderPreviewError, MAX_EXECUTABLE_HEADER_BYTES};

const CONSOLE: u16 = 3;
const WINDOW: u16 = 2;
const DLL: u16 = 0x2002;
const PROGRAM: u16 = 0x0002;

fn put(bytes: &mut [u8], offset: usize, value: &[u8]) {
    bytes[offset..offset + value.len()].copy_from_slice(value);
}

/// A node of a version resource: its length, the length of its value, its type, name, value, and children.
fn version_node(name: &str, value: &[u8], text: bool, children: &[Vec<u8>]) -> Vec<u8> {
    let mut node = vec![0u8; 6];
    let units = name.encode_utf16().chain([0]).flat_map(u16::to_le_bytes);
    node.extend(units);
    node.resize(node.len().next_multiple_of(4), 0);
    node.extend(value);
    for child in children {
        node.resize(node.len().next_multiple_of(4), 0);
        node.extend(child);
    }
    let value_length = if text { value.len() / 2 } else { value.len() };
    let length = node.len() as u16;
    put(&mut node, 0, &length.to_le_bytes());
    put(&mut node, 2, &(value_length as u16).to_le_bytes());
    put(&mut node, 4, &u16::from(text).to_le_bytes());
    node
}

fn version_resource(strings: &[(&str, &str)], file_type: u32) -> Vec<u8> {
    let mut fixed = vec![0u8; 52];
    put(&mut fixed, 0, &0xFEEF_04BDu32.to_le_bytes());
    put(&mut fixed, 16, &0x0007_0001u32.to_le_bytes());
    put(&mut fixed, 36, &file_type.to_le_bytes());
    let strings = strings
        .iter()
        .map(|(name, value)| {
            let value = value
                .encode_utf16()
                .chain([0])
                .flat_map(u16::to_le_bytes)
                .collect::<Vec<_>>();
            version_node(name, &value, true, &[])
        })
        .collect::<Vec<_>>();
    let table = version_node("040904b0", &[], true, &strings);
    let info = version_node("StringFileInfo", &[], true, &[table]);
    version_node("VS_VERSION_INFO", &fixed, false, &[info])
}

/// A program whose only section holds its version, `gap` bytes into the file, with a certificate after it.
fn program(
    subsystem: u16,
    characteristics: u16,
    version: &[u8],
    gap: usize,
    signed: bool,
) -> Vec<u8> {
    let mut resources = vec![0u8; 0x58];
    // Type 16, then a name and a language that lead to the entry for the data.
    for (directory, id, target) in [
        (0usize, 16u32, 0x8000_0018u32),
        (0x18, 1, 0x8000_0030),
        (0x30, 0x409, 0x48),
    ] {
        put(&mut resources, directory + 14, &1u16.to_le_bytes());
        put(&mut resources, directory + 16, &id.to_le_bytes());
        put(&mut resources, directory + 20, &target.to_le_bytes());
    }
    put(&mut resources, 0x48, &0x2058u32.to_le_bytes());
    put(&mut resources, 0x4C, &(version.len() as u32).to_le_bytes());
    resources.extend(version);

    let mut bytes = vec![0u8; gap];
    put(&mut bytes, 0, b"MZ");
    put(&mut bytes, 0x3C, &0x80u32.to_le_bytes());
    put(&mut bytes, 0x80, b"PE\0\0");
    put(&mut bytes, 0x84, &0x8664u16.to_le_bytes());
    put(&mut bytes, 0x86, &1u16.to_le_bytes());
    put(&mut bytes, 0x94, &0xF0u16.to_le_bytes());
    put(&mut bytes, 0x96, &characteristics.to_le_bytes());
    let optional = 0x98;
    put(&mut bytes, optional, &0x20Bu16.to_le_bytes());
    put(&mut bytes, optional + 68, &subsystem.to_le_bytes());
    put(&mut bytes, optional + 108, &16u32.to_le_bytes());
    let directories = optional + 112;
    put(&mut bytes, directories + 16, &0x2000u32.to_le_bytes());
    let size = (resources.len() as u32).to_le_bytes();
    put(&mut bytes, directories + 20, &size);
    let section = optional + 0xF0;
    put(&mut bytes, section, b".rsrc");
    put(&mut bytes, section + 8, &size);
    put(&mut bytes, section + 12, &0x2000u32.to_le_bytes());
    put(&mut bytes, section + 16, &size);
    put(&mut bytes, section + 20, &(gap as u32).to_le_bytes());
    bytes.extend(resources);
    if signed {
        let certificate = bytes.len() as u32;
        put(&mut bytes, directories + 32, &certificate.to_le_bytes());
        put(&mut bytes, directories + 36, &24u32.to_le_bytes());
        bytes.extend(24u32.to_le_bytes());
        bytes.extend(0x0200u16.to_le_bytes());
        bytes.extend(2u16.to_le_bytes());
        bytes.extend([0u8; 16]);
    }
    bytes
}

fn card(name: &str, bytes: &[u8]) -> serde_json::Value {
    let json = render_executable_reader(&mut Cursor::new(bytes), name, bytes.len() as i64, 0, None)
        .unwrap();
    let preview: serde_json::Value = serde_json::from_str(&json).unwrap();
    assert_eq!(preview["kind"], "executable");
    preview["card"].clone()
}

fn value<'a>(card: &'a serde_json::Value, list: &str, id: &str) -> Option<&'a str> {
    card[list]
        .as_array()?
        .iter()
        .find(|fact| fact["id"] == id)?["value"]
        .as_str()
}

const PAINT: [(&str, &str); 5] = [
    ("CompanyName", "Example Ltd."),
    ("FileDescription", "Paint tool"),
    ("FileVersion", "7.1.0.0"),
    ("ProductName", "Example Suite"),
    ("ProductVersion", "7.1.0+4f3a2b1c"),
];

#[test]
fn program_is_described_by_its_version_wherever_that_lies() {
    let version = version_resource(&PAINT, 1);
    for gap in [0x400, MAX_EXECUTABLE_HEADER_BYTES + 0x1000] {
        let card = card("paint.exe", &program(WINDOW, PROGRAM, &version, gap, true));

        assert_eq!(card["name"], "Paint tool");
        assert_eq!(card["variant"], "application");
        assert_eq!(value(&card, "facts", "publisher"), Some("Example Ltd."));
        assert_eq!(value(&card, "facts", "version"), Some("7.1.0"));
        assert_eq!(value(&card, "facts", "architecture"), Some("x64"));
        assert_eq!(value(&card, "facts", "signature"), Some("present"));
        assert_eq!(value(&card, "technical", "product"), Some("Example Suite"));
        assert!(value(&card, "technical", "Certificate table").is_some());
    }
}

#[test]
fn version_leaves_what_build_tools_append_to_the_technical_details() {
    for (written, shown) in [
        ("11.0.1 @Commit: d203efbc", "11.0.1"),
        ("10.0.26100.1 (WinBuild.160101.0800)", "10.0.26100.1"),
        ("3.0 beta 2", "3.0 beta 2"),
    ] {
        let version = version_resource(&[("ProductVersion", written)], 1);
        let card = card("a.exe", &program(WINDOW, PROGRAM, &version, 0x400, false));

        assert_eq!(value(&card, "facts", "version"), Some(shown));
        assert_eq!(value(&card, "technical", "productVersion"), Some(written));
    }
}

#[test]
fn program_without_a_version_or_signature_says_so_by_leaving_out() {
    let card = card("tool.exe", &program(CONSOLE, PROGRAM, &[], 0x400, false));

    assert!(card.get("name").is_none());
    assert_eq!(card["variant"], "consoleApplication");
    assert_eq!(value(&card, "facts", "publisher"), None);
    assert_eq!(value(&card, "facts", "version"), None);
    assert_eq!(value(&card, "facts", "signature"), Some("absent"));
}

#[test]
fn libraries_and_drivers_are_told_from_programs() {
    let library = version_resource(&[], 2);
    let driver = version_resource(&[], 3);
    for (name, characteristics, version, expected) in [
        ("shell.dll", DLL, &library, "library"),
        ("disk.sys", PROGRAM, &library, "driver"),
        ("disk.bin", PROGRAM, &driver, "driver"),
    ] {
        let card = card(
            name,
            &program(WINDOW, characteristics, version, 0x400, false),
        );
        assert_eq!(card["variant"], expected, "{name}");
        // Without a text the number of the version is all there is.
        assert_eq!(value(&card, "facts", "version"), Some("7.1.0.0"), "{name}");
    }
}

#[test]
fn damaged_distant_parts_only_leave_facts_out() {
    let version = version_resource(&PAINT, 1);
    let gap = MAX_EXECUTABLE_HEADER_BYTES + 0x1000;
    let bytes = program(WINDOW, PROGRAM, &version, gap, true);
    let directories = 0x98 + 112;

    let cut = card("paint.exe", &bytes[..gap + 0x40]);
    assert_eq!(value(&cut, "facts", "publisher"), None);
    assert_eq!(value(&cut, "facts", "architecture"), Some("x64"));

    for address in [0u32, 0x2000, 0xFFFF_FFF0] {
        for size in [0u32, 8, 0xFFFF_FFFF] {
            for directory in [directories + 16, directories + 32] {
                let mut damaged = bytes.clone();
                put(&mut damaged, directory, &address.to_le_bytes());
                put(&mut damaged, directory + 4, &size.to_le_bytes());
                let card = card("paint.exe", &damaged);
                assert_eq!(value(&card, "facts", "architecture"), Some("x64"));
            }
        }
    }
    for offset in (gap..bytes.len()).step_by(5) {
        let mut damaged = bytes.clone();
        damaged[offset] ^= 0xFF;
        card("paint.exe", &damaged);
    }
}

extern "C" fn cancelled() -> bool {
    true
}

#[test]
fn cancelled_program_is_not_read() {
    let bytes = program(WINDOW, PROGRAM, &[], 0x400, false);
    assert!(matches!(
        render_executable_reader(&mut Cursor::new(&bytes), "a.exe", 0, 0, Some(cancelled)),
        Err(ReaderPreviewError::Cancelled)
    ));
}
