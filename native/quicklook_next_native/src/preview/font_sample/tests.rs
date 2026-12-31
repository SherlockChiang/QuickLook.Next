use skrifa::raw::FontRef;
use skrifa::MetadataProvider;

use super::super::font::tests::box_font;
use super::{
    render_font_sample, render_font_sample_bgra_reader, sample_rows, ReaderPreviewError, LATIN,
    LATIN_SMALL,
};

const ENGLISH: u16 = 0x409;

fn font_with(texts: &[&str]) -> Vec<u8> {
    let characters = texts
        .iter()
        .flat_map(|text| text.chars())
        .filter(|character| *character != ' ')
        .collect::<Vec<_>>();
    box_font(&characters, &[(ENGLISH, 1, "Quick Sans")])
}

fn rows(texts: &[&str]) -> Vec<String> {
    let bytes = font_with(texts);
    let font = FontRef::new(&bytes).unwrap();
    sample_rows(&font.charmap())
        .into_iter()
        .map(|row| row.text)
        .collect()
}

extern "C" fn cancelled() -> bool {
    true
}

#[test]
fn sample_shows_only_what_the_font_covers() {
    let latin = rows(&[LATIN, LATIN_SMALL]);
    assert_eq!(latin[0], "Aa Bb Cc");
    assert!(latin.iter().any(|row| row == LATIN));
    assert!(!latin.iter().any(|row| row.contains('0')));

    let chinese = rows(&[
        LATIN,
        LATIN_SMALL,
        "0123456789",
        "天地玄黄宇宙洪荒永和们龙いろはにほへとちりぬるを",
    ]);
    assert_eq!(chinese[0], "Aa Bb 永和");
    assert_eq!(chinese[1], "天地玄黄 宇宙洪荒");
    assert!(!chinese.iter().any(|row| row.starts_with('い')));
    assert!(chinese.iter().any(|row| row == "0123456789"));

    let japanese = rows(&["天地玄黄宇宙洪荒いろはにほへとちりぬるを"]);
    assert_eq!(japanese, ["天地玄黄 宇宙洪荒", "いろはにほへと ちりぬるを"]);
}

#[test]
fn sample_of_a_symbol_font_is_a_grid_of_its_first_symbols() {
    let symbols = (0xE000u32..0xE100)
        .filter_map(char::from_u32)
        .collect::<String>();
    let grid = rows(&[&symbols]);

    assert_eq!(grid.len(), super::SYMBOL_ROWS);
    assert_eq!(grid[0].chars().count(), super::SYMBOL_COLUMNS);
    assert!(grid[0].starts_with('\u{E000}'));
}

#[test]
fn sample_of_a_font_with_emoji_starts_with_them() {
    let emoji = rows(&["😀🐶✅", LATIN, LATIN_SMALL]);
    assert_eq!(emoji[..2], ["😀🐶✅", LATIN]);

    let only = rows(&["😀0123456789"]);
    assert_eq!(only, ["😀", "0123456789"]);
}

#[test]
fn symbols_stand_in_the_middle_of_their_columns() {
    let (width, height, bgra) =
        render_font_sample(font_with(&["\u{E000}\u{E001}"]), 640, None).unwrap();
    let step = 640 / super::SYMBOL_COLUMNS;

    let inked = |column: usize| {
        (0..height as usize).any(|y| bgra[(y * width as usize + column) * 4 + 3] != 0)
    };
    for middle in [step / 2, step + step / 2] {
        let left = (0..step / 2)
            .take_while(|offset| inked(middle - offset))
            .count();
        let right = (0..step / 2)
            .take_while(|offset| inked(middle + offset))
            .count();
        assert!(left > 2 && left.abs_diff(right) <= 2, "{left} {right}");
    }
    assert!(!inked(step) && !inked(step * 3));
}

#[test]
fn sample_draws_black_letters_in_the_asked_width() {
    let bytes = font_with(&[LATIN, LATIN_SMALL, "0123456789"]);
    let (width, height, bgra) = render_font_sample(bytes, 800, None).unwrap();

    assert_eq!(width, 800);
    assert!((200..=600).contains(&height), "height {height}");
    assert_eq!(bgra.len(), (width * height * 4) as usize);
    let solid = bgra.chunks_exact(4).filter(|pixel| pixel[3] == 255).count();
    assert!(solid > 10_000, "solid pixels {solid}");
    assert!(bgra.chunks_exact(4).all(|pixel| pixel[..3] == [0, 0, 0]));
}

#[test]
fn sample_checks_length_limits_and_cancellation() {
    let bytes = font_with(&[LATIN, LATIN_SMALL]);
    let mut source = std::io::Cursor::new(&bytes);
    assert!(matches!(
        render_font_sample_bgra_reader(&mut source, bytes.len() as u64 + 1, 640, None),
        Err(ReaderPreviewError::LengthMismatch)
    ));
    let mut source = std::io::Cursor::new(&bytes);
    assert!(matches!(
        render_font_sample_bgra_reader(&mut source, 1 << 40, 640, None),
        Err(ReaderPreviewError::LimitExceeded)
    ));
    assert!(matches!(
        render_font_sample(bytes.clone(), 640, Some(cancelled)),
        Err(ReaderPreviewError::Cancelled)
    ));
    assert!(matches!(
        render_font_sample(b"wOFF not a font".to_vec(), 640, None),
        Err(ReaderPreviewError::Malformed)
    ));
}

#[test]
fn sample_survives_damaged_fonts() {
    let bytes = font_with(&["天地玄黄宇宙洪荒"]);
    for index in (0..bytes.len()).step_by(7) {
        let mut damaged = bytes.clone();
        damaged[index] ^= 0xFF;
        if let Ok((width, height, bgra)) = render_font_sample(damaged, 64, None) {
            assert_eq!(bgra.len(), (width * height * 4) as usize);
        }
    }
}

/// The same font with a red box, scaled down to half its size, as the color version of its first letter.
fn with_red_first_letter(font: &[u8]) -> Vec<u8> {
    let mut colr = Vec::new();
    for value in [1u16, 0] {
        colr.extend(value.to_be_bytes());
    }
    // Only the list of glyphs is there. It follows the header.
    colr.extend([0u8; 8]);
    colr.extend(0u16.to_be_bytes());
    for offset in [34u32, 0, 0, 0, 0] {
        colr.extend(offset.to_be_bytes());
    }
    colr.extend(1u32.to_be_bytes());
    colr.extend(1u16.to_be_bytes());
    colr.extend(10u32.to_be_bytes());
    colr.extend([16u8, 0, 0, 8, 0x20, 0, 0x20, 0]);
    colr.extend([10u8, 0, 0, 6, 0, 1]);
    colr.extend([2u8, 0, 0, 0x40, 0]);

    let mut cpal = Vec::new();
    for value in [0u16, 1, 1, 1] {
        cpal.extend(value.to_be_bytes());
    }
    cpal.extend(14u32.to_be_bytes());
    cpal.extend(0u16.to_be_bytes());
    cpal.extend([0u8, 0, 255, 255]);

    let number = |at: usize| u32::from_be_bytes(font[at..at + 4].try_into().unwrap()) as usize;
    let count = u16::from_be_bytes([font[4], font[5]]) as usize;
    let mut tables = vec![(*b"COLR", colr), (*b"CPAL", cpal)];
    tables.extend((0..count).map(|index| {
        let record = 12 + 16 * index;
        let start = number(record + 8);
        let tag = font[record..record + 4].try_into().unwrap();
        (tag, font[start..start + number(record + 12)].to_vec())
    }));
    let mut result = font[..4].to_vec();
    result.extend((tables.len() as u16).to_be_bytes());
    result.extend(&font[6..12]);
    let mut data = Vec::new();
    for (tag, table) in &tables {
        let start = 12 + 16 * tables.len() + data.len();
        result.extend(tag);
        for value in [0, start as u32, table.len() as u32] {
            result.extend(value.to_be_bytes());
        }
        data.extend(table);
        data.resize(data.len().next_multiple_of(4), 0);
    }
    result.extend(data);
    result
}

#[test]
fn colored_symbols_keep_their_color_and_size() {
    let font = with_red_first_letter(&font_with(&["\u{E000}\u{E001}"]));
    let (width, height, bgra) = render_font_sample(font, 640, None).unwrap();

    assert!((20..=60).contains(&height), "height {height}");
    let pixel = |column: usize| {
        let row = height as usize * 3 / 4;
        &bgra[(row * width as usize + column) * 4..][..4]
    };
    let step = 640 / super::SYMBOL_COLUMNS;
    let red = (0..step).filter(|column| pixel(*column) == [0, 0, 255, 255]);
    let black = (step..step * 2).filter(|column| pixel(*column) == [0, 0, 0, 255]);
    assert!(red.count() > 3);
    assert!(black.count() > 8);
}
