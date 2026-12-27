use std::cell::Cell;
use std::collections::BTreeMap;
use std::io::{Read, Seek};

use quick_xml::events::Event;
use quick_xml::Reader;
use zip::ZipArchive;

mod flow;
mod kept;
mod measure;
mod numbering;
mod pages;
mod styles;

#[cfg(test)]
mod tests;

use super::super::{
    file_name, local_xml_name, normalize_preview_lines, office_error_json,
    office_preview_json_with_layout, office_reader_error, office_text_json, read_office_zip_text,
    truncate_preview_text, xml_general_ref, xml_unescape_str, OfficeContext, OfficeLayoutDto,
    OfficeResult, OpenPreview, ReaderPreviewError, MAX_OFFICE_TEXT_CHARS,
};
use super::image::append_office_media_summary;
use super::package::{alternate_content, Package};
use super::theme::{Color, ColorMap, Palette, Theme};
use super::window::{PageWindow, MAX_OFFICE_PAGES};
use super::xml::{XmlNode, XmlTree};
use flow::Converter;
use kept::KEPT_DOCUMENTS;
use numbering::Numbering;
use pages::{sections, Document, Progress, MAX_CHECKPOINT_BYTES};
use styles::{dips, east_asian_script, toggle, Styles, WordTheme};

const MAX_DOCUMENT_PART_BYTES: u64 = 16 * 1024 * 1024;
const MAX_HEADER_PARTS: usize = 24;
const PACKAGE_PART: &str = "_rels/.rels";
const PROPERTIES_PART: &str = "docProps/app.xml";

pub(in crate::preview) fn render_docx<R: Read + Seek>(
    path: &str,
    zip: &mut ZipArchive<R>,
    context: &mut OfficeContext,
    window: PageWindow,
) -> OfficeResult<String> {
    let filename = file_name(path);
    let Some(mut word) = WordDocument::open(context, zip)? else {
        return Ok(office_error_json(
            path,
            "DOCX",
            "word/document.xml not found",
        ));
    };
    let root = word.parts[&word.document].root();
    let mut text = format!("Name: {filename}\nKind: Word document\n");
    append_office_media_summary(&mut text, &word.package.media_names());
    let stories = word.stories(context)?;
    if !stories.is_empty() {
        text.push_str(&format!("Headers/footers:\n{stories}\n"));
    }
    let body = wordprocessing_text(context, root)?;
    if body.trim().is_empty() {
        text.push_str("Status: no extractable text");
    } else {
        text.push('\n');
        text.push_str(&truncate_preview_text(&body));
    }
    let layout = word.build_docx_layout(context, window)?;
    Ok(office_preview_json_with_layout(
        path, "DOCX", text, "plain", "text", layout,
    ))
}

/// Some pages of a document whose preview is already open. Only the first request reads the file.
pub(in crate::preview) fn docx_pages<R: Read + Seek>(
    open_zip: impl FnOnce() -> Result<ZipArchive<R>, ReaderPreviewError>,
    context: &mut OfficeContext,
    window: PageWindow,
    preview: OpenPreview,
) -> Result<Option<OfficeLayoutDto>, ReaderPreviewError> {
    let mut word = match KEPT_DOCUMENTS.take(preview) {
        Some(word) => word,
        None => {
            let opened = WordDocument::open(context, &mut open_zip()?);
            let Some(word) = opened.map_err(office_reader_error)? else {
                return Ok(None);
            };
            word
        }
    };
    let layout = word.build_docx_layout(context, window);
    // Also when it was cancelled: the next request goes on from the pages it reached.
    KEPT_DOCUMENTS.keep(preview, word);
    layout.map_err(office_reader_error)
}

/// Lets the document of one preview stay parsed between its page requests. Returns the preview's
/// ID, or 0 when too many are open.
pub(in crate::preview) fn open_office_pages() -> u64 {
    KEPT_DOCUMENTS.open()
}

pub(in crate::preview) fn close_office_pages(id: u64) {
    KEPT_DOCUMENTS.close(id);
}

pub(in crate::preview) fn render_odf<R: Read + Seek>(
    path: &str,
    zip: &mut ZipArchive<R>,
    context: &mut OfficeContext,
) -> OfficeResult<String> {
    let filename = file_name(path);
    let Some(xml) = read_office_zip_text(context, zip, "content.xml", MAX_DOCUMENT_PART_BYTES)?
    else {
        return Ok(office_error_json(
            path,
            "OpenDocument",
            "content.xml not found",
        ));
    };
    let body = extract_open_document_text(context, &xml)?;
    Ok(office_text_json(
        path,
        "OpenDocument",
        format!(
            "Name: {filename}\nKind: OpenDocument\n\n{}",
            truncate_preview_text(&body)
        ),
    ))
}

/// Reads the main part and everything its pages use. Returns the main part's name.
fn load_document<R: Read + Seek>(
    context: &mut OfficeContext,
    zip: &mut ZipArchive<R>,
    package: &mut Package,
) -> OfficeResult<Option<String>> {
    let mut document = "word/document.xml".to_string();
    if !package.load(context, zip, &document, MAX_DOCUMENT_PART_BYTES)? {
        // Word on the web names the part differently.
        package.load_optional(context, zip, PACKAGE_PART, 1024 * 1024)?;
        let target = package
            .parse(context, PACKAGE_PART)?
            .and_then(|tree| main_part(tree.root()));
        let Some(target) = target else {
            return Ok(None);
        };
        if !package.load(context, zip, &target, MAX_DOCUMENT_PART_BYTES)? {
            return Ok(None);
        }
        document = target;
    }
    for kind in ["styles", "numbering", "settings", "theme"] {
        if let Some(part) = package.target_of_kind(&document, kind) {
            package.load_optional(context, zip, &part, 8 * 1024 * 1024)?;
        }
    }
    let stories = header_footer_parts(package, &document);
    for owner in std::iter::once(&document).chain(&stories) {
        if *owner != document {
            package.load_optional(context, zip, owner, 1024 * 1024)?;
        }
        for kind in ["chart", "diagramDrawing"] {
            for part in package.targets_of_kind(owner, kind) {
                package.load_optional(context, zip, &part, 8 * 1024 * 1024)?;
            }
        }
    }
    package.load_optional(context, zip, PROPERTIES_PART, 256 * 1024)?;
    Ok(Some(document))
}

fn main_part(relationships: XmlNode<'_>) -> Option<String> {
    relationships
        .children()
        .find(|node| {
            node.attr("Type")
                .is_some_and(|kind| kind.ends_with("/officeDocument"))
        })
        .and_then(|node| node.attr("Target"))
        .map(|target| target.trim_start_matches('/').to_string())
        .filter(|target| target.starts_with("word/"))
}

fn header_footer_parts(package: &Package, document: &str) -> Vec<String> {
    let mut parts = package.targets_of_kind(document, "header");
    parts.extend(package.targets_of_kind(document, "footer"));
    parts.sort();
    parts.dedup();
    parts.truncate(MAX_HEADER_PARTS);
    parts
}

/// A document with its XML and what earlier windows found out about its pages. Cancellation and
/// response budgets belong to one window only.
struct WordDocument {
    package: Package,
    document: String,
    parts: BTreeMap<String, XmlTree<'static>>,
    sections: Vec<pages::Section>,
    /// Word stored where it broke the pages itself.
    has_rendered_breaks: bool,
    progress: Progress,
}

impl WordDocument {
    fn open<R: Read + Seek>(
        context: &mut OfficeContext,
        zip: &mut ZipArchive<R>,
    ) -> OfficeResult<Option<Self>> {
        let mut package = Package::open(context, zip, "word/media/")?;
        let Some(document) = load_document(context, zip, &mut package)? else {
            return Ok(None);
        };
        let mut xml = package.take_parts();
        let Some(body_xml) = xml.remove(&document) else {
            return Ok(None);
        };
        xml.remove(PACKAGE_PART);
        let mut parts = BTreeMap::new();
        // Parse the body last so a large document cannot use up its own styles' node budget.
        for (name, part) in xml.into_iter().chain([(document.clone(), body_xml)]) {
            parts.insert(name, XmlTree::parse_owned(context, part)?);
        }
        let mirrored = package
            .target_of_kind(&document, "settings")
            .and_then(|part| parts.get(&part))
            .and_then(|tree| toggle(tree.root(), "mirrorMargins"))
            == Some(true);
        let body = parts[&document].root().child("body");
        let sections = body
            .map(|node| sections(node, &document, &package, mirrored))
            .unwrap_or_default();
        let has_rendered_breaks = body
            .and_then(|node| node.descendant("lastRenderedPageBreak"))
            .is_some();
        context.check_cancelled()?;
        Ok(Some(Self {
            package,
            document,
            parts,
            sections,
            has_rendered_breaks,
            progress: Progress::default(),
        }))
    }

    fn stories(&self, context: &OfficeContext) -> OfficeResult<String> {
        header_footer_text(context, &self.package, &self.parts, &self.document)
    }

    /// Roughly the memory this takes, with room for all checkpoints.
    fn retained_bytes(&self) -> usize {
        let trees = self.parts.values().map(XmlTree::retained_bytes);
        let nodes = self.sections.iter().map(|section| section.nodes.len() * 4);
        self.package.retained_bytes()
            + trees.sum::<usize>()
            + nodes.sum::<usize>()
            + MAX_CHECKPOINT_BYTES
    }

    fn build_docx_layout(
        &mut self,
        context: &OfficeContext,
        window: PageWindow,
    ) -> OfficeResult<Option<OfficeLayoutDto>> {
        context.check_cancelled()?;
        if self.sections.is_empty() {
            return Ok(None);
        }
        let (parts, package, document) = (&self.parts, &self.package, self.document.as_str());
        let tree = &parts[document];
        let root = tree.root();
        let related = |kind: &str| {
            let part = package.target_of_kind(document, kind)?;
            let (name, tree) = parts.get_key_value(&part)?;
            Some((name.as_str(), tree.root()))
        };
        let settings = related("settings").map(|(_, root)| root);
        let theme = related("theme")
            .map(|(part, root)| Theme::parse(part, root))
            .unwrap_or_default();
        let colors = ColorMap::default();
        let theme = WordTheme {
            palette: Palette {
                theme: &theme,
                map: &colors,
                placeholder: None,
            },
            script: east_asian_script(settings),
        };
        let mut numbering = Numbering::parse(related("numbering").map(|(_, root)| root));
        let styles = Styles::parse(related("styles").map(|(_, root)| root), theme);
        numbering.link_styles(&styles);
        let converter = Converter {
            office: context,
            package,
            parts,
            theme,
            styles: &styles,
            numbering: &numbering,
            default_tab: settings
                .and_then(|node| node.child("defaultTabStop"))
                .and_then(|node| dips(node, "val"))
                .filter(|value| *value > 1.0)
                .unwrap_or(48.0),
            grid: Cell::new(None),
        };
        let setting = |name: &str| settings.and_then(|node| toggle(node, name)) == Some(true);
        package.start_page();
        let result = Document {
            converter: &converter,
            sections: &self.sections,
            part: document,
            has_rendered_breaks: self.has_rendered_breaks,
            different_even_pages: setting("evenAndOddHeaders"),
            background: root
                .child("background")
                .filter(|_| setting("displayBackgroundShape"))
                .and_then(|node| node.attr("color"))
                .and_then(|value| Color::from_hex(&value))
                .map(Color::hex),
        }
        .build(window, &mut self.progress)?;
        let totals = result.totals;
        let represented_page_count = totals.count;
        let is_cut = totals.share < 1.0 || tree.is_cut();
        let Some(size) = totals.sizes.first() else {
            return Ok(None);
        };
        let (width, height) = (size.width, size.height);
        let total_page_count = if is_cut {
            let stored = parts
                .get(PROPERTIES_PART)
                .and_then(|tree| tree.root().child("Pages"))
                .and_then(|node| node.text().trim().parse::<usize>().ok())
                .unwrap_or(0);
            let estimated = represented_page_count as f64 / totals.share.max(0.001);
            let estimated = (estimated.ceil() as usize).min(100_000);
            (if stored > represented_page_count {
                stored
            } else {
                estimated
            })
            .max(represented_page_count + 1)
        } else {
            represented_page_count
        };
        Ok(Some(OfficeLayoutDto {
            layout_kind: "document".to_string(),
            width,
            height,
            represented_page_count: window.reachable(represented_page_count, result.pages.len()),
            total_page_count,
            total_is_estimate: totals.share < 1.0 && window.layout_limit() < MAX_OFFICE_PAGES,
            page_limit: window.page_limit(),
            page_sizes: if totals.sizes.len() > 1 {
                totals.sizes
            } else {
                Vec::new()
            },
            pages: result.pages,
            layers: Vec::new(),
        }))
    }
}

fn header_footer_text(
    context: &OfficeContext,
    package: &Package,
    parts: &BTreeMap<String, XmlTree<'_>>,
    document: &str,
) -> OfficeResult<String> {
    let mut lines = Vec::new();
    for part in header_footer_parts(package, document).iter().take(8) {
        let Some(tree) = parts.get(part) else {
            continue;
        };
        let text = wordprocessing_text(context, tree.root())?;
        if !text.trim().is_empty() {
            lines.push(format!("- {}: {text}", file_name(part)));
        }
    }
    Ok(lines.join("\n"))
}

/// Plain text of a Word part with simple markers for headings, lists, tables and breaks.
fn wordprocessing_text(context: &OfficeContext, root: XmlNode<'_>) -> OfficeResult<String> {
    let mut out = String::new();
    append_flow_text(context, root, 0, &mut out)?;
    Ok(normalize_preview_lines(&out))
}

fn append_flow_text(
    context: &OfficeContext,
    node: XmlNode<'_>,
    depth: usize,
    out: &mut String,
) -> OfficeResult<()> {
    if depth > 64 || out.len() > MAX_OFFICE_TEXT_CHARS * 4 {
        return Ok(());
    }
    for child in node.children() {
        match child.name() {
            "p" => {
                context.check_cancelled()?;
                let mut text = String::new();
                append_inline_text(child, depth, &mut text);
                if !text.trim().is_empty() {
                    out.push_str(&paragraph_prefix(child));
                    out.push_str(&text);
                }
                out.push('\n');
                if child.path(&["pPr", "sectPr"]).is_some() {
                    out.push_str("[section break]\n");
                }
            }
            "tr" => {
                let mut cells = Vec::new();
                append_cell_texts(context, child, depth + 1, &mut cells)?;
                if cells.iter().any(|cell| !cell.is_empty()) {
                    out.push_str(&format!("| {} |\n", cells.join(" | ")));
                }
            }
            "sectPr" => out.push_str("[section break]\n"),
            "del" | "moveFrom" => {}
            _ => append_flow_text(context, child, depth + 1, out)?,
        }
    }
    Ok(())
}

fn append_cell_texts(
    context: &OfficeContext,
    row: XmlNode<'_>,
    depth: usize,
    cells: &mut Vec<String>,
) -> OfficeResult<()> {
    for child in row.children() {
        if child.is("tc") {
            let mut text = String::new();
            append_flow_text(context, child, depth + 1, &mut text)?;
            cells.push(text.split_whitespace().collect::<Vec<_>>().join(" "));
        } else if depth < 64 {
            append_cell_texts(context, child, depth + 1, cells)?;
        }
    }
    Ok(())
}

fn append_inline_text(node: XmlNode<'_>, depth: usize, out: &mut String) {
    if depth > 64 {
        return;
    }
    for child in node.children() {
        match child.name() {
            "t" => out.push_str(&child.text()),
            "tab" => out.push('\t'),
            "br" if child.attr("type").as_deref() == Some("page") => {
                out.push_str("\n[page break]\n");
            }
            "br" | "cr" => out.push('\n'),
            "pPr" | "rPr" | "del" | "moveFrom" => {}
            // A text box is a block of its own inside the line.
            "p" => {
                append_inline_text(child, depth + 1, out);
                out.push('\n');
            }
            "AlternateContent" => {
                let branch = alternate_content(child, |requires| requires.starts_with("wp"));
                if let Some(branch) = branch {
                    append_inline_text(branch, depth + 1, out);
                }
            }
            _ => append_inline_text(child, depth + 1, out),
        }
    }
}

fn paragraph_prefix(paragraph: XmlNode<'_>) -> String {
    let Some(properties) = paragraph.child("pPr") else {
        return String::new();
    };
    let style = properties
        .child("pStyle")
        .and_then(|node| node.attr("val"))
        .unwrap_or_default()
        .to_ascii_lowercase();
    if style == "title" {
        return "# ".to_string();
    }
    if let Some(rest) = style.strip_prefix("heading") {
        let level = rest.parse::<usize>().unwrap_or(1).clamp(1, 6);
        return format!("{} ", "#".repeat(level));
    }
    if properties.child("numPr").is_some() {
        return "- ".to_string();
    }
    String::new()
}

/// Text of the paragraphs, headings and table cells in an OpenDocument `content.xml`.
fn extract_open_document_text(context: &OfficeContext, xml: &str) -> OfficeResult<String> {
    let mut reader = Reader::from_str(xml);
    let mut out = String::new();
    let mut paragraph_depth = 0usize;
    let mut event_count = 0;
    loop {
        let event = reader.read_event();
        event_count += 1;
        context.check_xml_event(event_count)?;
        match event {
            Ok(Event::Start(e)) => {
                if matches!(local_xml_name(e.name().as_ref()).as_str(), "p" | "h") {
                    paragraph_depth += 1;
                }
            }
            Ok(Event::End(e)) => {
                if matches!(local_xml_name(e.name().as_ref()).as_str(), "p" | "h") {
                    paragraph_depth = paragraph_depth.saturating_sub(1);
                    out.push('\n');
                }
            }
            Ok(Event::Empty(e)) if paragraph_depth > 0 => {
                match local_xml_name(e.name().as_ref()).as_str() {
                    "tab" => out.push('\t'),
                    "line-break" => out.push('\n'),
                    "s" => out.push(' '),
                    _ => {}
                }
            }
            Ok(Event::Text(e)) if paragraph_depth > 0 => {
                out.push_str(&xml_unescape_str(e.as_ref()));
            }
            Ok(Event::GeneralRef(e)) if paragraph_depth > 0 => {
                out.push_str(&xml_general_ref(e.as_ref()));
            }
            Ok(Event::CData(e)) if paragraph_depth > 0 => out.push_str(e.as_ref()),
            Ok(Event::Eof) | Err(_) => break,
            _ => {}
        }
        if out.len() > MAX_OFFICE_TEXT_CHARS * 4 {
            break;
        }
    }
    Ok(normalize_preview_lines(&out))
}
