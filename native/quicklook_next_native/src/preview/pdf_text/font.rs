//! What the codes of a font stand for and how wide its glyphs are.

use std::collections::HashMap;
use std::sync::{Arc, Mutex, PoisonError};

use encoding_rs::{Encoding, BIG5, EUC_KR, GBK, SHIFT_JIS, UTF_16BE};
use lopdf::{dictionary, Dictionary, Document, Object};

use super::characters;
use super::cmap::CMap;

const MAX_CMAP_BYTES: usize = 4 * 1024 * 1024;
const MAX_CACHED_FONTS: usize = 512;
const MAX_WIDTHS: usize = 131_072;

/// Everything is in parts of the font size.
pub(super) struct Font {
    codes: Codes,
    pub(super) ascent: f64,
    pub(super) descent: f64,
    pub(super) is_vertical: bool,
}

enum Codes {
    Simple(Box<[SimpleGlyph; 256]>),
    Composite(Composite),
}

#[derive(Clone, Default)]
struct SimpleGlyph {
    text: Box<str>,
    width: f64,
}

struct Composite {
    encoding: CodeEncoding,
    unicode: CMap,
    /// By character identifier, in order: the first, the last and their width.
    widths: Vec<(u32, u32, f64)>,
    default_width: f64,
}

enum CodeEncoding {
    /// Two bytes that are the character identifier.
    Identity,
    Embedded(CMap),
    /// One of the encodings that every reader knows by name. Its codes are characters already.
    Named(&'static Encoding),
}

pub(super) struct Glyph<'a> {
    pub(super) text: &'a str,
    pub(super) width: f64,
    /// Word spacing goes to this one-byte code only, whatever it looks like.
    pub(super) is_space_code: bool,
}

impl Font {
    pub(super) fn load(document: &Document, font: &Dictionary) -> Self {
        let mut unicode = stream(document, font, b"ToUnicode")
            .map(|data| CMap::parse(&data))
            .unwrap_or_default();
        let subtype = name(document, font, b"Subtype");
        let descendant = (subtype == b"Type0")
            .then(|| value(document, font, b"DescendantFonts"))
            .flatten()
            .and_then(|fonts| match fonts {
                Object::Array(fonts) => fonts.first(),
                other => Some(other),
            })
            .and_then(|font| document.dereference(font).ok())
            .and_then(|(_, font)| font.as_dict().ok());
        let mut font = match descendant {
            Some(descendant) => {
                let encoding = CodeEncoding::of(document, font);
                let is_vertical = match &encoding {
                    CodeEncoding::Embedded(map) => map.is_vertical,
                    _ => name(document, font, b"Encoding").ends_with(b"V"),
                };
                let (ascent, descent) = height(document, descendant, 0.001);
                Self {
                    codes: Codes::Composite(Composite {
                        encoding,
                        unicode: std::mem::take(&mut unicode),
                        widths: composite_widths(document, descendant),
                        default_width: number(document, descendant, b"DW").unwrap_or(1000.0)
                            / 1000.0,
                    }),
                    ascent,
                    descent,
                    is_vertical,
                }
            }
            None => {
                let unit = if subtype == b"Type3" {
                    type3_unit(document, font)
                } else {
                    0.001
                };
                let (ascent, descent) = height(document, font, unit);
                Self {
                    codes: Codes::Simple(simple_glyphs(document, font, &unicode, unit)),
                    ascent,
                    descent,
                    is_vertical: false,
                }
            }
        };
        if font.is_vertical {
            // The boxes of upright characters stand on the line, half of them on either side.
            (font.ascent, font.descent) = (0.5, 0.5);
        }
        font
    }

    /// Takes the glyphs of a string apart. `show` stops it by returning false.
    pub(super) fn show(&self, mut bytes: &[u8], mut show: impl FnMut(Glyph) -> bool) {
        let mut text = String::new();
        while !bytes.is_empty() {
            let (glyph, length) = match &self.codes {
                Codes::Simple(glyphs) => {
                    let glyph = &glyphs[usize::from(bytes[0])];
                    let glyph = Glyph {
                        text: &glyph.text,
                        width: glyph.width,
                        is_space_code: bytes[0] == b' ',
                    };
                    (glyph, 1)
                }
                Codes::Composite(font) => {
                    text.clear();
                    let (width, length) = font.next(bytes, &mut text);
                    let glyph = Glyph {
                        text: &text,
                        // Characters that stand below each other are all one high.
                        width: if self.is_vertical { 1.0 } else { width },
                        is_space_code: length == 1 && bytes[0] == b' ',
                    };
                    (glyph, length)
                }
            };
            if !show(glyph) {
                return;
            }
            bytes = &bytes[length..];
        }
    }
}

impl CodeEncoding {
    fn of(document: &Document, font: &Dictionary) -> Self {
        if let Some(data) = stream(document, font, b"Encoding") {
            return Self::Embedded(CMap::parse(&data));
        }
        let name = String::from_utf8_lossy(name(document, font, b"Encoding"));
        // The names tell which characters the codes are; the maps themselves are not in the file.
        let encodings: [(&[&str], &'static Encoding); 5] = [
            (&["UCS2", "UTF16"], UTF_16BE),
            (&["GBK", "GB-", "GBpc"], GBK),
            (&["B5", "HKscs", "ETen"], BIG5),
            (&["RKSJ"], SHIFT_JIS),
            (&["KSC"], EUC_KR),
        ];
        encodings
            .into_iter()
            .find(|(parts, _)| parts.iter().any(|part| name.contains(part)))
            .map_or(Self::Identity, |(_, encoding)| Self::Named(encoding))
    }
}

impl Composite {
    fn next(&self, bytes: &[u8], text: &mut String) -> (f64, usize) {
        let two = || match *bytes {
            [high, low, ..] => (u32::from(high) << 8 | u32::from(low), 2),
            [single] => (u32::from(single), 1),
            [] => (0, 1),
        };
        let (code, length) = match &self.encoding {
            CodeEncoding::Identity => two(),
            CodeEncoding::Embedded(map) => map.next_code(bytes),
            CodeEncoding::Named(encoding) if *encoding == UTF_16BE => two(),
            // Half-width katakana have one byte as well.
            CodeEncoding::Named(encoding) => match bytes[0] {
                0..=0x80 => (u32::from(bytes[0]), 1),
                0xA0..=0xDF if *encoding == SHIFT_JIS => (u32::from(bytes[0]), 1),
                _ => two(),
            },
        };
        let is_known = self
            .unicode
            .text(code, |character| characters::push(text, character));
        let width = match &self.encoding {
            CodeEncoding::Named(encoding) => {
                if !is_known {
                    let (decoded, _) = encoding.decode_without_bom_handling(&bytes[..length]);
                    decoded.chars().for_each(|c| characters::push(text, c));
                }
                // The map to character identifiers would be needed for the exact width.
                let is_narrow = text.chars().all(|c| c < '\u{2000}');
                self.default_width * if is_narrow { 0.5 } else { 1.0 }
            }
            CodeEncoding::Identity => self.width(code),
            CodeEncoding::Embedded(map) => self.width(map.identifier(code).unwrap_or(code)),
        };
        (width, length)
    }

    fn width(&self, id: u32) -> f64 {
        let after = self.widths.partition_point(|&(first, _, _)| first <= id);
        match self.widths[..after].last() {
            Some(&(_, last, width)) if id <= last => width,
            _ => self.default_width,
        }
    }
}

fn composite_widths(document: &Document, font: &Dictionary) -> Vec<(u32, u32, f64)> {
    let mut widths = Vec::new();
    let Some(Object::Array(entries)) = value(document, font, b"W") else {
        return widths;
    };
    let mut entries = entries
        .iter()
        .filter_map(|entry| document.dereference(entry).ok())
        .map(|(_, entry)| entry);
    // Either `first [width width …]` or `first last width`.
    while let (Some(first), Some(second)) = (entries.next(), entries.next()) {
        let Some(first) = as_number(first).map(|first| first as u32) else {
            break;
        };
        if let Object::Array(list) = second {
            for (offset, width) in (0u32..).zip(list) {
                if widths.len() >= MAX_WIDTHS {
                    break;
                }
                let id = first.saturating_add(offset);
                if let Some(width) = as_number(width) {
                    widths.push((id, id, width / 1000.0));
                }
            }
        } else if let (Some(last), Some(width)) =
            (as_number(second), entries.next().and_then(as_number))
        {
            widths.push((first, last as u32, width / 1000.0));
        }
        if widths.len() >= MAX_WIDTHS {
            break;
        }
    }
    widths.sort_by_key(|range| range.0);
    widths
}

fn simple_glyphs(
    document: &Document,
    font: &Dictionary,
    unicode: &CMap,
    unit: f64,
) -> Box<[SimpleGlyph; 256]> {
    let mut glyphs = Box::new(std::array::from_fn(|_| SimpleGlyph::default()));
    let encoding = value(document, font, b"Encoding");
    let base = match encoding {
        Some(Object::Name(name)) => name.as_slice(),
        Some(Object::Dictionary(encoding)) => name(document, encoding, b"BaseEncoding"),
        _ => b"",
    };
    // Fonts of Windows mean its encoding when they name none.
    let base = match base {
        b"" if name(document, font, b"Subtype") == b"TrueType" => b"WinAnsiEncoding",
        b"" => b"StandardEncoding".as_slice(),
        base => base,
    };
    let base_font = dictionary! {
        "Type" => "Font",
        "Encoding" => Object::Name(base.to_vec()),
    };
    let mut texts: Vec<String> = (0..=255).map(|code| known(&base_font, code)).collect();
    if let Some(Object::Dictionary(encoding)) = encoding {
        if let Some(Object::Array(differences)) = value(document, encoding, b"Differences") {
            let mut code = 0usize;
            for difference in differences {
                if let Some(first) = as_number(difference) {
                    code = first.max(0.0) as usize;
                } else if let (Object::Name(name), Some(text)) = (difference, texts.get_mut(code)) {
                    *text = glyph_name(name);
                    code += 1;
                }
            }
        }
    }

    let first = number(document, font, b"FirstChar").unwrap_or(0.0).max(0.0) as usize;
    let widths = match value(document, font, b"Widths") {
        Some(Object::Array(widths)) => widths.as_slice(),
        _ => &[],
    };
    let standard = StandardWidths::of(name(document, font, b"BaseFont"));
    let missing = value(document, font, b"FontDescriptor")
        .and_then(|descriptor| descriptor.as_dict().ok())
        .and_then(|descriptor| number(document, descriptor, b"MissingWidth"));
    for (code, (glyph, encoded)) in glyphs.iter_mut().zip(texts).enumerate() {
        let mut text = String::new();
        if !unicode.text(code as u32, |c| characters::push(&mut text, c)) {
            text.clear();
            encoded.chars().for_each(|c| characters::push(&mut text, c));
        }
        let width = code
            .checked_sub(first)
            .and_then(|index| widths.get(index))
            .and_then(|width| document.dereference(width).ok())
            .and_then(|(_, width)| as_number(width));
        glyph.width = match width {
            Some(width) => width * unit,
            None if widths.is_empty() => standard.width(&text),
            None => missing.unwrap_or(0.0) * unit,
        };
        glyph.text = text.into();
    }
    glyphs
}

/// What a glyph name of an encoding stands for, or nothing for a name that only this font knows.
fn glyph_name(name: &[u8]) -> String {
    let name = name.split(|byte| *byte == b'.').next().unwrap_or_default();
    let mut text = String::new();
    for part in name.split(|byte| *byte == b'_') {
        let digits = part
            .strip_prefix(b"uni")
            .or_else(|| part.strip_prefix(b"u"))
            .filter(|digits| digits.len() >= 4)
            .and_then(|digits| std::str::from_utf8(digits).ok());
        let character = digits
            .and_then(|digits| u32::from_str_radix(digits, 16).ok())
            .and_then(char::from_u32);
        match character {
            Some(character) => text.push(character),
            None => {
                let font = dictionary! {
                    "Type" => "Font",
                    "Encoding" => dictionary! {
                        "Differences" => vec![1.into(), Object::Name(part.to_vec())],
                    },
                };
                text.push_str(&known(&font, 1));
            }
        }
    }
    text
}

// The library knows the standard encodings and the names of glyphs, but tells them for fonts only.
fn known(font: &Dictionary, code: u8) -> String {
    let nothing = Document::new();
    font.get_font_encoding_with_limit(&nothing, 0)
        .and_then(|encoding| encoding.bytes_to_string(&[code]))
        .unwrap_or_default()
}

/// Type 3 fonts have a scale of their own.
fn type3_unit(document: &Document, font: &Dictionary) -> f64 {
    match value(document, font, b"FontMatrix") {
        Some(Object::Array(matrix)) => matrix
            .first()
            .and_then(as_number)
            .map(f64::abs)
            .filter(|unit| *unit > 0.0)
            .unwrap_or(0.001),
        _ => 0.001,
    }
}

/// How far glyphs reach above and below the line. Fonts often do not tell, or tell nonsense.
fn height(document: &Document, font: &Dictionary, unit: f64) -> (f64, f64) {
    let descriptor =
        value(document, font, b"FontDescriptor").and_then(|descriptor| descriptor.as_dict().ok());
    let of = |key| {
        descriptor
            .and_then(|descriptor| number(document, descriptor, key))
            .map(|value| value * unit)
    };
    let ascent = of(b"Ascent").filter(|ascent| (0.5..=1.2).contains(ascent));
    let descent = of(b"Descent")
        .map(f64::abs)
        .filter(|descent| (0.1..=0.5).contains(descent));
    (ascent.unwrap_or(0.85), descent.unwrap_or(0.22))
}

pub(super) fn value<'a>(
    document: &'a Document,
    dictionary: &'a Dictionary,
    key: &[u8],
) -> Option<&'a Object> {
    let (_, value) = document.dereference(dictionary.get(key).ok()?).ok()?;
    Some(value)
}

pub(super) fn number(document: &Document, dictionary: &Dictionary, key: &[u8]) -> Option<f64> {
    value(document, dictionary, key).and_then(as_number)
}

pub(super) fn as_number(object: &Object) -> Option<f64> {
    match object {
        Object::Integer(value) => Some(*value as f64),
        Object::Real(value) if value.is_finite() => Some(f64::from(*value)),
        _ => None,
    }
}

fn name<'a>(document: &'a Document, dictionary: &'a Dictionary, key: &[u8]) -> &'a [u8] {
    value(document, dictionary, key)
        .and_then(|name| name.as_name().ok())
        .unwrap_or_default()
}

fn stream(document: &Document, dictionary: &Dictionary, key: &[u8]) -> Option<Vec<u8>> {
    let Some(Object::Stream(stream)) = value(document, dictionary, key) else {
        return None;
    };
    stream.get_plain_content_with_limit(MAX_CMAP_BYTES).ok()
}

/// The fonts that pages have used so far, by where they are in the document.
#[derive(Default)]
pub(super) struct Fonts(Mutex<HashMap<usize, Arc<Font>>>);

impl Fonts {
    /// `font` must belong to the document that these fonts are kept with.
    pub(super) fn get(&self, document: &Document, font: &Dictionary) -> Arc<Font> {
        let key = std::ptr::from_ref(font).addr();
        if let Some(font) = self
            .0
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .get(&key)
        {
            return Arc::clone(font);
        }
        let loaded = Arc::new(Font::load(document, font));
        let mut fonts = self.0.lock().unwrap_or_else(PoisonError::into_inner);
        if fonts.len() >= MAX_CACHED_FONTS {
            fonts.clear();
        }
        fonts.insert(key, Arc::clone(&loaded));
        loaded
    }
}

/// Widths of the fonts that a file may use without describing them, for the characters from space
/// to tilde.
struct StandardWidths(Option<&'static [u16; 95]>);

impl StandardWidths {
    fn of(name: &[u8]) -> Self {
        let name = String::from_utf8_lossy(name).to_ascii_lowercase();
        let is_bold = name.contains("bold") || name.contains("black");
        let is_italic = name.contains("italic") || name.contains("oblique");
        Self(if name.contains("courier") || name.contains("mono") {
            None
        } else if name.contains("times") || name.contains("serif") || name.contains("georgia") {
            Some(match (is_bold, is_italic) {
                (false, false) => &TIMES,
                (true, false) => &TIMES_BOLD,
                (false, true) => &TIMES_ITALIC,
                (true, true) => &TIMES_BOLD_ITALIC,
            })
        } else if is_bold {
            Some(&HELVETICA_BOLD)
        } else {
            Some(&HELVETICA)
        })
    }

    fn width(&self, text: &str) -> f64 {
        let Some(widths) = self.0 else {
            return 0.6;
        };
        let width = text.chars().next().and_then(|character| {
            let index = u32::from(character).checked_sub(32)?;
            widths.get(index as usize)
        });
        f64::from(*width.unwrap_or(&556)) / 1000.0
    }
}

static HELVETICA: [u16; 95] = [
    278, 278, 355, 556, 556, 889, 667, 222, 333, 333, 389, 584, 278, 333, 278, 278, 556, 556, 556,
    556, 556, 556, 556, 556, 556, 556, 278, 278, 584, 584, 584, 556, 1015, 667, 667, 722, 722, 667,
    611, 778, 722, 278, 500, 667, 556, 833, 722, 778, 667, 778, 722, 667, 611, 722, 667, 944, 667,
    667, 611, 278, 278, 278, 469, 556, 222, 556, 556, 500, 556, 556, 278, 556, 556, 222, 222, 500,
    222, 833, 556, 556, 556, 556, 333, 500, 278, 556, 500, 722, 500, 500, 500, 334, 260, 334, 584,
];
static HELVETICA_BOLD: [u16; 95] = [
    278, 333, 474, 556, 556, 889, 722, 278, 333, 333, 389, 584, 278, 333, 278, 278, 556, 556, 556,
    556, 556, 556, 556, 556, 556, 556, 333, 333, 584, 584, 584, 611, 975, 722, 722, 722, 722, 667,
    611, 778, 722, 278, 556, 722, 611, 833, 722, 778, 667, 778, 722, 667, 611, 722, 667, 944, 667,
    667, 611, 333, 278, 333, 584, 556, 278, 556, 611, 556, 611, 556, 333, 611, 611, 278, 278, 556,
    278, 889, 611, 611, 611, 611, 389, 556, 333, 611, 556, 778, 556, 556, 500, 389, 280, 389, 584,
];
static TIMES: [u16; 95] = [
    250, 333, 408, 500, 500, 833, 778, 333, 333, 333, 500, 564, 250, 333, 250, 278, 500, 500, 500,
    500, 500, 500, 500, 500, 500, 500, 278, 278, 564, 564, 564, 444, 921, 722, 667, 667, 722, 611,
    556, 722, 722, 333, 389, 722, 611, 889, 722, 722, 556, 722, 667, 556, 611, 722, 722, 944, 722,
    722, 611, 333, 278, 333, 469, 500, 333, 444, 500, 444, 500, 444, 333, 500, 500, 278, 278, 500,
    278, 778, 500, 500, 500, 500, 333, 389, 278, 500, 500, 722, 500, 500, 444, 480, 200, 480, 541,
];
static TIMES_BOLD: [u16; 95] = [
    250, 333, 555, 500, 500, 1000, 833, 333, 333, 333, 500, 570, 250, 333, 250, 278, 500, 500, 500,
    500, 500, 500, 500, 500, 500, 500, 333, 333, 570, 570, 570, 500, 930, 722, 667, 722, 722, 667,
    611, 778, 778, 389, 500, 778, 667, 944, 722, 778, 611, 778, 722, 556, 667, 722, 722, 1000, 722,
    722, 667, 333, 278, 333, 581, 500, 333, 500, 556, 444, 556, 444, 333, 500, 556, 278, 333, 556,
    278, 833, 556, 500, 556, 556, 444, 389, 333, 556, 500, 722, 500, 500, 444, 394, 220, 394, 520,
];
static TIMES_ITALIC: [u16; 95] = [
    250, 333, 420, 500, 500, 833, 778, 333, 333, 333, 500, 675, 250, 333, 250, 278, 500, 500, 500,
    500, 500, 500, 500, 500, 500, 500, 333, 333, 675, 675, 675, 500, 920, 611, 611, 667, 722, 611,
    611, 722, 722, 333, 444, 667, 556, 833, 667, 722, 611, 722, 611, 500, 556, 722, 611, 833, 611,
    556, 556, 389, 278, 389, 422, 500, 333, 500, 500, 444, 500, 444, 278, 500, 500, 278, 278, 444,
    278, 722, 500, 500, 500, 500, 389, 389, 278, 500, 444, 667, 444, 444, 389, 400, 275, 400, 541,
];
static TIMES_BOLD_ITALIC: [u16; 95] = [
    250, 389, 555, 500, 500, 833, 778, 333, 333, 333, 500, 570, 250, 333, 250, 278, 500, 500, 500,
    500, 500, 500, 500, 500, 500, 500, 333, 333, 570, 570, 570, 500, 832, 667, 667, 667, 722, 667,
    667, 722, 778, 389, 500, 667, 611, 889, 722, 722, 611, 722, 667, 556, 611, 722, 667, 889, 667,
    611, 611, 333, 278, 333, 570, 500, 333, 500, 500, 444, 500, 444, 333, 500, 556, 278, 278, 500,
    278, 778, 556, 500, 500, 500, 389, 389, 278, 556, 444, 667, 500, 444, 389, 348, 220, 348, 570,
];
