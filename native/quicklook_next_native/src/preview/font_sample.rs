//! A picture of a font's own letters, drawn from the previewed file alone.
//!
//! Only characters the font covers are drawn, so no other font and no placeholder box is needed.
//! The letters are black on transparent. The App colors them for its theme, and keeps colored emoji.

use std::io::Read;
use std::sync::Arc;

use resvg::tiny_skia::{Pixmap, Transform};
use resvg::usvg::{fontdb, Node, Options, Rect, Tree};
use skrifa::charmap::Charmap;
use skrifa::raw::FileRef;
use skrifa::MetadataProvider;

use super::bounded::{preview_cancelled, read_reader_prefix_cancelable};
use super::font::MAX_FONT_BYTES;
use super::types::ReaderPreviewError;

pub(crate) const MAX_FONT_SAMPLE_WIDTH: u32 = 1_920;

/// The sample is laid out in these units and then scaled to the asked width.
const LAYOUT_WIDTH: f32 = 640.0;
/// The App keeps this much room for the letters.
const MAX_LAYOUT_HEIGHT: f32 = 376.0;
const ROW_GAP: f32 = 14.0;
/// A row that must shrink more than this is left out.
const MIN_ROW_SCALE: f32 = 0.3;
const SYMBOL_COLUMNS: usize = 10;
const SYMBOL_ROWS: usize = 5;
const SYMBOL_SIZE: f32 = 36.0;

const LATIN: &str = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
const LATIN_SMALL: &str = "abcdefghijklmnopqrstuvwxyz";
const DIGITS: &str = "0123456789";
const PANGRAM: &str = "The quick brown fox jumps over the lazy dog";
/// The same first line of the Thousand Character Classic, in both ways of writing it.
const HAN: [&str; 2] = ["天地玄黄 宇宙洪荒", "天地玄黃 宇宙洪荒"];
const HAN_SENTENCES: [&str; 2] = ["海内存知己，天涯若比邻", "海內存知己，天涯若比鄰"];
/// Sentences for fonts made for other scripts. The first that a font covers are shown.
const OTHER_SCRIPTS: [&str; 10] = [
    "키스의 고유조건은 입술끼리 만나야 한다",
    "いろはにほへと ちりぬるを",
    "Съешь же ещё этих мягких французских булок",
    "Ξεσκεπάζω την ψυχοφθόρα βδελυγμία",
    "نص حكيم له سر قاطع وذو شأن عظيم",
    "דג סקרן שט בים מאוכזב ולפתע מצא חברה",
    "เป็นมนุษย์สุดประเสริฐเลิศคุณค่า",
    "ऋषियों को सताने वाले दुष्ट राक्षसों के राजा",
    "আমার সোনার বাংলা",
    "யாமறிந்த மொழிகளிலே தமிழ்மொழி",
];
const MAX_OTHER_SCRIPTS: usize = 2;
/// Fonts with emoji also hold plain letters, but nobody opens them to see those.
const EMOJI: &str = "😀😂😍🤔😎😭👍🙏❤🔥🐶🐱🦊🐼🌸🌈☀⭐🍎🍕🚗✈🚀⚽🎮🎁🎉📷💡✅";

struct SampleRow {
    text: String,
    size: f32,
    /// Each character stands in the middle of a column of its own, instead of running text.
    grid: bool,
}

impl SampleRow {
    fn line(text: &str, size: f32) -> Self {
        Self {
            text: text.to_string(),
            size,
            grid: false,
        }
    }
}

struct PlacedRow {
    tree: Tree,
    transform: Transform,
}

/// Draws the sample `target_width` pixels wide as premultiplied BGRA.
pub(crate) fn render_font_sample_bgra_reader<R: Read>(
    reader: &mut R,
    expected_length: u64,
    target_width: u32,
    cancel_cb: Option<extern "C" fn() -> bool>,
) -> Result<(u32, u32, Vec<u8>), ReaderPreviewError> {
    if expected_length > MAX_FONT_BYTES as u64 {
        return Err(ReaderPreviewError::LimitExceeded);
    }
    let bytes = read_reader_prefix_cancelable(reader, MAX_FONT_BYTES, cancel_cb)?;
    if bytes.len() as u64 != expected_length {
        return Err(ReaderPreviewError::LengthMismatch);
    }
    render_font_sample(bytes, target_width, cancel_cb)
}

fn render_font_sample(
    bytes: Vec<u8>,
    target_width: u32,
    cancel_cb: Option<extern "C" fn() -> bool>,
) -> Result<(u32, u32, Vec<u8>), ReaderPreviewError> {
    let rows = {
        let file = FileRef::new(&bytes).map_err(|_| ReaderPreviewError::Malformed)?;
        let font = file
            .fonts()
            .next()
            .and_then(Result::ok)
            .ok_or(ReaderPreviewError::Malformed)?;
        sample_rows(&font.charmap())
    };
    let mut database = fontdb::Database::new();
    let face = database.push_face_info(sample_face(bytes));
    let options = sample_options(database, face);

    let mut placed = Vec::new();
    let mut top = 0.0f32;
    for row in rows {
        if preview_cancelled(cancel_cb) {
            return Err(ReaderPreviewError::Cancelled);
        }
        let Some((row, height)) = place_row(&row, top, &options) else {
            continue;
        };
        if top + height > MAX_LAYOUT_HEIGHT {
            break;
        }
        placed.push(row);
        top += height + ROW_GAP;
    }
    if placed.is_empty() {
        return Err(ReaderPreviewError::Malformed);
    }

    let width = target_width.clamp(1, MAX_FONT_SAMPLE_WIDTH);
    let scale = width as f32 / LAYOUT_WIDTH;
    let height = ((top - ROW_GAP) * scale).ceil().max(1.0) as u32;
    let mut pixmap = Pixmap::new(width, height).ok_or(ReaderPreviewError::LimitExceeded)?;
    for row in placed {
        if preview_cancelled(cancel_cb) {
            return Err(ReaderPreviewError::Cancelled);
        }
        let transform = row.transform.post_scale(scale, scale);
        resvg::render(&row.tree, transform, &mut pixmap.as_mut());
    }
    let mut bgra = pixmap.take();
    for pixel in bgra.chunks_exact_mut(4) {
        pixel.swap(0, 2);
    }
    if preview_cancelled(cancel_cb) {
        return Err(ReaderPreviewError::Cancelled);
    }
    Ok((width, height, bgra))
}

/// The first face of the file. Its names do not matter here, so a font without any is fine too.
fn sample_face(bytes: Vec<u8>) -> fontdb::FaceInfo {
    fontdb::FaceInfo {
        id: fontdb::ID::dummy(),
        source: fontdb::Source::Binary(Arc::new(bytes)),
        index: 0,
        families: vec![("sample".to_string(), fontdb::Language::English_UnitedStates)],
        post_script_name: String::new(),
        style: fontdb::Style::Normal,
        weight: fontdb::Weight::NORMAL,
        stretch: fontdb::Stretch::Normal,
        monospaced: false,
    }
}

/// Text is drawn with the previewed face, whatever its name is and whatever it lacks.
fn sample_options(database: fontdb::Database, face: fontdb::ID) -> Options<'static> {
    let mut options = Options::default();
    options.image_href_resolver.resolve_data = Box::new(|_, _, _| None);
    options.image_href_resolver.resolve_string = Box::new(|_, _| None);
    options.font_resolver.select_font = Box::new(move |_, _| Some(face));
    options.font_resolver.select_fallback = Box::new(|_, _, _| None);
    options.fontdb = Arc::new(database);
    options
}

/// Lays out one row below `top`, shrunk to the sample's width. Returns its height as well.
fn place_row(row: &SampleRow, top: f32, options: &Options) -> Option<(PlacedRow, f32)> {
    let tree = Tree::from_str(&row_svg(row), options).ok()?;
    let ink = ink_bounds(&tree)?;
    let scale = (LAYOUT_WIDTH / ink.width()).min(1.0);
    if scale < MIN_ROW_SCALE {
        return None;
    }
    // Rows keep the rhythm of their size even when no letter of theirs goes up or down far.
    let above = (-ink.top()).max(row.size * 0.72) * scale;
    let below = ink.bottom().max(row.size * 0.18) * scale;
    let left = if row.grid { 0.0 } else { -ink.left() * scale };
    let transform = Transform::from_scale(scale, scale).post_translate(left, top + above);
    Some((PlacedRow { tree, transform }, above + below))
}

/// The baseline is at zero, so the drawing may lie outside of the document's own size.
fn row_svg(row: &SampleRow) -> String {
    let mut text = String::new();
    for character in row.text.chars() {
        match character {
            '&' => text.push_str("&amp;"),
            '<' => text.push_str("&lt;"),
            other => text.push(other),
        }
    }
    let (x, anchor) = if row.grid {
        let step = LAYOUT_WIDTH / SYMBOL_COLUMNS as f32;
        let middles = (0..row.text.chars().count())
            .map(|column| ((column as f32 + 0.5) * step).to_string())
            .collect::<Vec<_>>();
        (middles.join(" "), "middle")
    } else {
        ("0".to_string(), "start")
    };
    format!(
        "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{LAYOUT_WIDTH}\" height=\"100\">\
         <text x=\"{x}\" y=\"0\" text-anchor=\"{anchor}\" font-family=\"sample\" font-size=\"{}\">{text}</text></svg>",
        row.size
    )
}

fn ink_bounds(tree: &Tree) -> Option<Rect> {
    fn text_bounds(node: &Node) -> Option<Rect> {
        match node {
            // The plain bounding box is in font units for glyphs that have colors.
            Node::Text(text) => text
                .flattened()
                .abs_layer_bounding_box()
                .map(|bounds| bounds.to_rect()),
            Node::Group(group) => group.children().iter().find_map(text_bounds),
            _ => None,
        }
    }
    let bounds = tree.root().children().iter().find_map(text_bounds)?;
    let sane = |value: f32| value.is_finite() && value.abs() < 100_000.0;
    (sane(bounds.width()) && sane(bounds.height()) && bounds.width() > 0.5 && bounds.height() > 0.5)
        .then_some(bounds)
}

fn sample_rows(charmap: &Charmap) -> Vec<SampleRow> {
    let covers = |text: &str| {
        text.chars()
            .all(|character| character == ' ' || charmap.map(character).is_some())
    };
    // Symbol fonts put pictures where other fonts have letters.
    if charmap.is_symbol() {
        return symbol_rows(charmap);
    }
    let latin = covers(LATIN) && covers(LATIN_SMALL);
    let han = HAN.iter().position(|text| covers(text));
    let others = OTHER_SCRIPTS
        .iter()
        .enumerate()
        // Fonts for Chinese also hold the letters of their neighbors, but are not made for them.
        .filter(|(index, _)| han.is_none() || (*index < 2 && !covers("们龙")))
        .map(|(_, text)| *text)
        .filter(|text| covers(text))
        .take(MAX_OTHER_SCRIPTS)
        .collect::<Vec<_>>();
    let emoji = if charmap.map('😀').is_some() {
        EMOJI
            .chars()
            .filter(|character| charmap.map(*character).is_some())
            .collect::<Vec<_>>()
    } else {
        Vec::new()
    };
    if !latin && han.is_none() && others.is_empty() && emoji.is_empty() {
        return symbol_rows(charmap);
    }

    let mut rows = Vec::new();
    let title = match (latin, han) {
        _ if !emoji.is_empty() => "",
        (true, Some(_)) => "Aa Bb 永和",
        (true, None) => "Aa Bb Cc",
        (false, Some(_)) => "永和九年",
        (false, None) => "",
    };
    rows.extend(grid_rows(&emoji));
    if !title.is_empty() && covers(title) {
        rows.push(SampleRow::line(title, 72.0));
    }
    if let Some(script) = han {
        rows.push(SampleRow::line(HAN[script], 36.0));
    }
    rows.extend(others.iter().map(|text| SampleRow::line(text, 28.0)));
    if latin {
        rows.push(SampleRow::line(LATIN, 26.0));
        rows.push(SampleRow::line(LATIN_SMALL, 26.0));
    }
    let digits = if covers("!?&@#%()") {
        format!("{DIGITS} !?&@#%()")
    } else {
        DIGITS.to_string()
    };
    if covers(DIGITS) {
        rows.push(SampleRow::line(&digits, 26.0));
    }
    // The same words getting smaller show how the font reads in running text.
    let han_sentence = han
        .map(|script| HAN_SENTENCES[script])
        .filter(|text| covers(text));
    for size in [20.0, 16.0, 13.0] {
        if latin {
            rows.push(SampleRow::line(PANGRAM, size));
        }
        if let Some(sentence) = han_sentence {
            rows.push(SampleRow::line(sentence, size));
        }
    }
    rows
}

/// The font's first pictures in a grid.
fn symbol_rows(charmap: &Charmap) -> Vec<SampleRow> {
    let characters = charmap
        .mappings()
        .filter_map(|(code, glyph)| {
            let character = char::from_u32(code)?;
            let drawable = glyph.to_u32() != 0
                && !character.is_control()
                && !character.is_whitespace()
                && !matches!(code, 0xAD | 0x200B..=0x200F | 0x2028..=0x202F | 0x2060..=0x206F)
                && !matches!(code, 0xFE00..=0xFE0F | 0xFEFF | 0xE0000..=0xE0FFF)
                // Where symbol fonts keep their space.
                && code != 0xF020
                && code & 0xFFFE != 0xFFFE;
            drawable.then_some(character)
        })
        .take(SYMBOL_COLUMNS * SYMBOL_ROWS)
        .collect::<Vec<_>>();
    grid_rows(&characters)
}

fn grid_rows(characters: &[char]) -> Vec<SampleRow> {
    characters
        .chunks(SYMBOL_COLUMNS)
        .map(|row| SampleRow {
            text: row.iter().collect(),
            size: SYMBOL_SIZE,
            grid: true,
        })
        .collect()
}

#[cfg(test)]
mod tests;
