use std::collections::BTreeMap;
use std::io::{Read, Seek};

use zip::ZipArchive;

mod chart;
mod document;
mod drawing_text;
mod geometry;
mod image;
mod layout;
mod package;
mod presentation;
mod shapes;
mod theme;
mod window;
mod workbook;
mod xml;

use super::{OfficeContext, OfficeResult, MAX_OFFICE_ZIP_ENTRIES};

pub(super) use document::{close_office_pages, docx_pages, open_office_pages};
pub(super) use document::{render_docx, render_odf};
pub(super) use image::{
    extract_office_image_bgra, extract_office_image_bgra_reader,
    extract_office_layout_image_bgra_reader, office_layout_image_ref_is_valid,
};
pub(super) use presentation::pptx_pages;
pub(super) use presentation::render_pptx;
pub(super) use window::PageWindow;
pub(super) use workbook::render_xlsx;

/// Parts named `{directory}{stem}{number}.xml`, in number order. Reads names only.
fn numbered_parts<R: Read + Seek>(
    context: &OfficeContext,
    zip: &ZipArchive<R>,
    directory: &str,
    stem: &str,
) -> OfficeResult<Vec<String>> {
    let mut parts = BTreeMap::new();
    for index in 0..zip.len().min(MAX_OFFICE_ZIP_ENTRIES) {
        context.check_cancelled()?;
        let Some(Ok(entry_name)) = zip.name_for_index(index) else {
            continue;
        };
        let name = entry_name.replace('\\', "/");
        let normalized = name.to_ascii_lowercase();
        let Some(file_name) = normalized.strip_prefix(directory) else {
            continue;
        };
        let Some(number) = file_name
            .strip_prefix(stem)
            .and_then(|value| value.strip_suffix(".xml"))
            .filter(|value| !value.is_empty() && value.bytes().all(|byte| byte.is_ascii_digit()))
            .and_then(|value| value.parse::<usize>().ok())
            .filter(|value| *value > 0)
        else {
            continue;
        };
        parts.entry(number).or_insert(name);
    }
    Ok(parts.into_values().collect())
}

fn count_numbered_parts<R: Read + Seek>(
    context: &OfficeContext,
    zip: &ZipArchive<R>,
    directory: &str,
    stem: &str,
) -> OfficeResult<usize> {
    Ok(numbered_parts(context, zip, directory, stem)?.len())
}
