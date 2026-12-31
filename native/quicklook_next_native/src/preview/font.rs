//! What a font file says about itself.

use std::io::Read;

use skrifa::raw::{FileRef, FontRef, TableProvider};
use skrifa::string::StringId;
use skrifa::MetadataProvider;

use super::bounded::read_reader_prefix_cancelable;
use super::card::PreviewCard;
use super::common::{format_bytes, read_u16_be, read_u32_be};
use super::file_name;
use super::types::ReaderPreviewError;

/// Large CJK collections are around 120 MB. A longer file is read only this far, without letters.
pub(super) const MAX_FONT_BYTES: usize = 128 * 1024 * 1024;
const MAX_LISTED_FACES: usize = 64;

pub(crate) fn render_font_reader<R: Read>(
    reader: &mut R,
    logical_name: &str,
    size: i64,
    modified_unix: i64,
    cancel_cb: Option<extern "C" fn() -> bool>,
) -> Result<String, ReaderPreviewError> {
    let bytes = read_reader_prefix_cancelable(reader, MAX_FONT_BYTES, cancel_cb)?;
    let complete = size >= 0 && bytes.len() as u64 == size as u64;
    let card = font_card(&bytes, complete, size, modified_unix);
    Ok(card.into_json("font", file_name(logical_name).to_string()))
}

fn font_card(bytes: &[u8], complete: bool, size: i64, modified_unix: i64) -> PreviewCard {
    if let Some(format) = web_font_format(bytes) {
        return web_font_card(bytes, format, size, modified_unix);
    }
    let Ok(file) = FileRef::new(bytes) else {
        return file_card(size, modified_unix);
    };
    let Some(font) = file.fonts().find_map(Result::ok) else {
        return file_card(size, modified_unix);
    };

    let family = english_name(
        &font,
        &[StringId::TYPOGRAPHIC_FAMILY_NAME, StringId::FAMILY_NAME],
    );
    let collection = matches!(file, FileRef::Collection(_));
    let variant = if collection { "collection" } else { "font" };
    let mut card =
        PreviewCard::new(&family, variant).with_letter_sample(complete && font.charmap().has_map());
    card.fact(
        "style",
        english_name(
            &font,
            &[
                StringId::TYPOGRAPHIC_SUBFAMILY_NAME,
                StringId::SUBFAMILY_NAME,
            ],
        ),
    );
    card.fact("localName", local_family_name(&font, &family));
    if let FileRef::Collection(collection) = &file {
        card.fact("fonts", collection.len().to_string());
    }
    card.fact("fontFormat", outline_format(&font));
    card.fact("version", short_version(&font));
    card.file_facts(size, modified_unix);
    add_technical_facts(&mut card, &file, &font);
    card
}

fn file_card(size: i64, modified_unix: i64) -> PreviewCard {
    let mut card = PreviewCard::new("", "font");
    card.file_facts(size, modified_unix);
    card
}

fn web_font_format(bytes: &[u8]) -> Option<&'static str> {
    if bytes.starts_with(b"wOFF") {
        Some("WOFF")
    } else if bytes.starts_with(b"wOF2") {
        Some("WOFF2")
    } else {
        None
    }
}

/// Web fonts are compressed as a whole. Their header is all that is read.
fn web_font_card(bytes: &[u8], format: &str, size: i64, modified_unix: i64) -> PreviewCard {
    let mut card = PreviewCard::new("", "webFont");
    card.fact("fontFormat", format);
    card.file_facts(size, modified_unix);
    if let Some(tables) = read_u16_be(bytes, 12) {
        card.technical("Tables", tables.to_string());
    }
    if let Some(size) = read_u32_be(bytes, 16) {
        card.technical("Uncompressed size", format_bytes(size as i64));
    }
    card
}

fn add_technical_facts(card: &mut PreviewCard, file: &FileRef, font: &FontRef) {
    if matches!(file, FileRef::Collection(_)) {
        let faces = file
            .fonts()
            .take(MAX_LISTED_FACES)
            .filter_map(Result::ok)
            .map(|face| english_name(&face, &[StringId::FULL_NAME, StringId::FAMILY_NAME]))
            .filter(|name| !name.is_empty())
            .collect::<Vec<_>>();
        card.technical("collectionFonts", faces.join(", "));
    }
    for (id, name) in [
        ("fullName", StringId::FULL_NAME),
        ("postScriptName", StringId::POSTSCRIPT_NAME),
        ("designer", StringId::DESIGNER),
        ("manufacturer", StringId::MANUFACTURER),
        ("website", StringId::VENDOR_URL),
        ("copyright", StringId::COPYRIGHT_NOTICE),
        ("license", StringId::LICENSE_DESCRIPTION),
        ("licenseUrl", StringId::LICENSE_URL),
    ] {
        card.technical(id, english_name(font, &[name]));
    }
    if let Ok(maxp) = font.maxp() {
        card.technical("glyphs", maxp.num_glyphs().to_string());
    }
    let axes = font
        .axes()
        .iter()
        .map(|axis| format!("{} {}–{}", axis.tag(), axis.min_value(), axis.max_value()))
        .collect::<Vec<_>>();
    card.technical("Variable axes", axes.join(", "));
}

/// The first of these names that the font has, in English when there is a choice.
fn english_name(font: &FontRef, ids: &[StringId]) -> String {
    ids.iter()
        .filter_map(|id| font.localized_strings(*id).english_or_first())
        .map(|name| name.chars().collect::<String>())
        .find(|name| !name.trim().is_empty())
        .unwrap_or_default()
}

/// The family name in the language the font was made for, such as 微软雅黑 for Microsoft YaHei.
fn local_family_name(font: &FontRef, family: &str) -> String {
    let rank = |language: &str| match language {
        "zh-CN" | "zh-Hans" => Some(0),
        language if language.starts_with("zh") => Some(1),
        language if language.starts_with("ja") => Some(2),
        language if language.starts_with("ko") => Some(3),
        _ => None,
    };
    [StringId::TYPOGRAPHIC_FAMILY_NAME, StringId::FAMILY_NAME]
        .into_iter()
        .find_map(|id| {
            font.localized_strings(id)
                .filter_map(|name| {
                    let rank = rank(name.language()?)?;
                    let value = name.chars().collect::<String>();
                    (!value.trim().is_empty() && value != family).then_some((rank, value))
                })
                .min_by_key(|(rank, _)| *rank)
        })
        .map(|(_, name)| name)
        .unwrap_or_default()
}

fn outline_format(font: &FontRef) -> &'static str {
    if font.cff().is_ok() || font.cff2().is_ok() {
        "OpenType (CFF)"
    } else {
        "TrueType"
    }
}

/// `Version 6.32;O365` without its prefix and the maker's own additions.
fn short_version(font: &FontRef) -> String {
    let version = english_name(font, &[StringId::VERSION_STRING]);
    let version = version.split(';').next().unwrap_or_default().trim();
    version
        .strip_prefix("Version ")
        .unwrap_or(version)
        .trim()
        .to_string()
}

#[cfg(test)]
pub(super) mod tests;
