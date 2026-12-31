use super::{font_card, render_font_reader};

/// A font whose every glyph is a filled box. The first glyph stands for missing characters.
pub(in crate::preview) fn box_font(characters: &[char], names: &[(u16, u16, &str)]) -> Vec<u8> {
    let mut characters = characters.to_vec();
    characters.sort_unstable();
    characters.dedup();
    let glyph_count = characters.len() as u16 + 1;

    // One contour with four corners, all of them on the outline.
    let mut glyph = Vec::new();
    for value in [1i16, 50, 0, 450, 700] {
        glyph.extend(value.to_be_bytes());
    }
    glyph.extend(3u16.to_be_bytes());
    glyph.extend(0u16.to_be_bytes());
    glyph.extend([1u8; 4]);
    for value in [50i16, 0, 400, 0, 0, 700, 0, -700] {
        glyph.extend(value.to_be_bytes());
    }
    glyph.resize(glyph.len().next_multiple_of(4), 0);

    let mut head = Vec::new();
    head.extend([0u8, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0]);
    head.extend(0x5F0F_3CF5u32.to_be_bytes());
    head.extend(0u16.to_be_bytes());
    head.extend(1000u16.to_be_bytes());
    head.extend([0u8; 16]);
    for value in [0i16, 0, 500, 700, 0, 8, 2, 1, 0] {
        head.extend(value.to_be_bytes());
    }

    let mut hhea = Vec::new();
    hhea.extend([0u8, 1, 0, 0]);
    for value in [800i16, -200, 0, 500, 0, 0, 450, 1, 0, 0, 0, 0, 0, 0, 0] {
        hhea.extend(value.to_be_bytes());
    }
    hhea.extend(glyph_count.to_be_bytes());

    let mut maxp = vec![0u8, 1, 0, 0];
    maxp.extend(glyph_count.to_be_bytes());
    maxp.resize(32, 0);

    let mut cmap = Vec::new();
    for value in [0u16, 1, 3, 10] {
        cmap.extend(value.to_be_bytes());
    }
    cmap.extend(12u32.to_be_bytes());
    cmap.extend(12u16.to_be_bytes());
    cmap.extend(0u16.to_be_bytes());
    cmap.extend((16 + 12 * characters.len() as u32).to_be_bytes());
    cmap.extend(0u32.to_be_bytes());
    cmap.extend((characters.len() as u32).to_be_bytes());
    for (index, character) in characters.iter().enumerate() {
        cmap.extend((*character as u32).to_be_bytes());
        cmap.extend((*character as u32).to_be_bytes());
        cmap.extend((index as u32 + 1).to_be_bytes());
    }

    let mut storage = Vec::new();
    let mut name = Vec::new();
    name.extend(0u16.to_be_bytes());
    name.extend((names.len() as u16).to_be_bytes());
    name.extend((6 + 12 * names.len() as u16).to_be_bytes());
    for (language, id, value) in names {
        let encoded = value
            .encode_utf16()
            .flat_map(u16::to_be_bytes)
            .collect::<Vec<_>>();
        for field in [
            3,
            1,
            *language,
            *id,
            encoded.len() as u16,
            storage.len() as u16,
        ] {
            name.extend(field.to_be_bytes());
        }
        storage.extend(encoded);
    }
    name.extend(storage);

    let glyphs = glyph.repeat(glyph_count as usize);
    let loca = (0..=glyph_count as u32)
        .flat_map(|index| (index * glyph.len() as u32).to_be_bytes())
        .collect::<Vec<_>>();
    let hmtx = [500u16.to_be_bytes(), 50u16.to_be_bytes()]
        .concat()
        .repeat(glyph_count as usize);
    // Long offsets.
    let long_loca = 1u16.to_be_bytes();
    head[50..52].copy_from_slice(&long_loca);

    let tables: [(&[u8; 4], Vec<u8>); 8] = [
        (b"cmap", cmap),
        (b"glyf", glyphs),
        (b"head", head),
        (b"hhea", hhea),
        (b"hmtx", hmtx),
        (b"loca", loca),
        (b"maxp", maxp),
        (b"name", name),
    ];
    let mut font = vec![0u8, 1, 0, 0];
    for value in [tables.len() as u16, 128, 3, 0] {
        font.extend(value.to_be_bytes());
    }
    let mut offset = 12 + 16 * tables.len();
    for (tag, table) in &tables {
        font.extend(*tag);
        font.extend(0u32.to_be_bytes());
        font.extend((offset as u32).to_be_bytes());
        font.extend((table.len() as u32).to_be_bytes());
        offset += table.len().next_multiple_of(4);
    }
    for (_, table) in &tables {
        font.extend(table);
        font.resize(font.len().next_multiple_of(4), 0);
    }
    font
}

const ENGLISH: u16 = 0x409;
const CHINESE: u16 = 0x804;
const GERMAN: u16 = 0x407;

fn card_json(bytes: &[u8], complete: bool) -> serde_json::Value {
    let card = font_card(bytes, complete, bytes.len() as i64, 0);
    let json = card.into_json("font", "sample.ttf".to_string());
    serde_json::from_str::<serde_json::Value>(&json).unwrap()["card"].take()
}

fn value<'a>(card: &'a serde_json::Value, group: &str, id: &str) -> Option<&'a str> {
    card[group]
        .as_array()?
        .iter()
        .find(|fact| fact["id"] == id)?["value"]
        .as_str()
}

#[test]
fn font_card_reads_names_in_english_and_the_language_it_was_made_for() {
    let font = box_font(
        &['A', 'B', '永'],
        &[
            (GERMAN, 1, "Schnelle Schrift"),
            (ENGLISH, 1, "Quick Sans Bold"),
            (CHINESE, 1, "快黑 粗体"),
            (ENGLISH, 2, "Regular"),
            (ENGLISH, 5, "Version 1.20;maker"),
            (ENGLISH, 6, "QuickSans-Bold"),
            (ENGLISH, 13, "Open Font License"),
            (ENGLISH, 16, "Quick Sans"),
            (CHINESE, 16, "快黑"),
            (ENGLISH, 17, "Bold"),
        ],
    );
    let card = card_json(&font, true);

    assert_eq!(card["name"], "Quick Sans");
    assert_eq!(card["variant"], "font");
    assert_eq!(card["letterSample"], true);
    assert_eq!(value(&card, "facts", "style"), Some("Bold"));
    assert_eq!(value(&card, "facts", "localName"), Some("快黑"));
    assert_eq!(value(&card, "facts", "fontFormat"), Some("TrueType"));
    assert_eq!(value(&card, "technical", "glyphs"), Some("4"));
    assert_eq!(value(&card, "facts", "version"), Some("1.20"));
    assert_eq!(
        value(&card, "technical", "postScriptName"),
        Some("QuickSans-Bold")
    );
    assert_eq!(
        value(&card, "technical", "license"),
        Some("Open Font License")
    );
}

#[test]
fn font_card_offers_no_letters_for_a_cut_font() {
    let font = box_font(&['A'], &[(ENGLISH, 1, "Quick Sans")]);
    assert!(card_json(&font, false).get("letterSample").is_none());

    let mut source = std::io::Cursor::new(&font);
    let json = render_font_reader(
        &mut source,
        r"C:\missing\quick.ttf",
        font.len() as i64 + 1,
        0,
        None,
    )
    .unwrap();
    assert!(!json.contains("letterSample"));
    assert!(json.contains("\"title\":\"quick.ttf\""));
}

#[test]
fn font_card_lists_the_fonts_of_a_collection() {
    let font = box_font(&['A'], &[(ENGLISH, 1, "Quick Sans"), (ENGLISH, 4, "Quick")]);
    let header = 20usize;
    let mut collection = b"ttcf".to_vec();
    collection.extend([0u8, 1, 0, 0]);
    collection.extend(2u32.to_be_bytes());
    collection.extend((header as u32).to_be_bytes());
    collection.extend((header as u32).to_be_bytes());
    let mut face = font.clone();
    for table in 0..8 {
        let field = 12 + table * 16 + 8;
        let offset = u32::from_be_bytes(face[field..field + 4].try_into().unwrap());
        face[field..field + 4].copy_from_slice(&(offset + header as u32).to_be_bytes());
    }
    collection.extend(face);

    let card = card_json(&collection, true);

    assert_eq!(card["variant"], "collection");
    assert_eq!(card["name"], "Quick Sans");
    assert_eq!(value(&card, "facts", "fonts"), Some("2"));
    assert_eq!(
        value(&card, "technical", "collectionFonts"),
        Some("Quick, Quick")
    );
}

#[test]
fn font_card_reads_only_the_header_of_web_fonts() {
    let mut woff = vec![0u8; 44];
    woff[0..4].copy_from_slice(b"wOFF");
    woff[12..14].copy_from_slice(&3u16.to_be_bytes());
    woff[16..20].copy_from_slice(&4096u32.to_be_bytes());

    let card = card_json(&woff, true);

    assert_eq!(card["variant"], "webFont");
    assert!(card.get("letterSample").is_none());
    assert_eq!(value(&card, "facts", "fontFormat"), Some("WOFF"));
    assert_eq!(value(&card, "technical", "Tables"), Some("3"));
    assert_eq!(
        value(&card, "technical", "Uncompressed size"),
        Some("4.00 KB")
    );
}

#[test]
fn font_card_survives_every_cut_and_damaged_font() {
    let font = box_font(
        &['A', '永'],
        &[(ENGLISH, 1, "Quick Sans"), (CHINESE, 1, "快黑")],
    );
    for length in 0..font.len() {
        let card = card_json(&font[..length], true);
        assert_eq!(value(&card, "facts", "size"), Some(&*length.to_string()));
    }
    for index in 0..font.len() {
        let mut damaged = font.clone();
        damaged[index] = 0xFF;
        assert!(card_json(&damaged, true)["facts"].is_array());
    }
}
