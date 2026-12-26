use std::io::{Cursor, Write};

use zip::ZipArchive;

mod content;
mod floating;
mod text;
mod windows;

use super::super::super::types::{OfficeBlockDto, OfficeParagraphDto};
use super::super::super::OfficeReadError;
use super::{
    build_docx_layout, header_footer_text, load_document, parse_parts, wordprocessing_text,
    OfficeContext, OfficeLayoutDto, OfficeResult, Package, PageWindow, XmlTree,
};

extern "C" fn always_cancel() -> bool {
    true
}

const RELATIONSHIPS: &str = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
const LETTER: &str = r#"<w:sectPr><w:pgSz w:w="12240" w:h="15840"/><w:pgMar w:top="1440" w:right="1440" w:bottom="1440" w:left="1440" w:header="720" w:footer="720"/></w:sectPr>"#;

type Entry = (&'static str, String);

fn body(content: &str) -> Entry {
    (
        "word/document.xml",
        format!("<w:document><w:body>{content}</w:body></w:document>"),
    )
}

fn relationships(targets: &[(&str, &str, &str)]) -> Entry {
    let targets = targets
        .iter()
        .map(|(id, kind, target)| {
            format!(r#"<Relationship Id="{id}" Type="{RELATIONSHIPS}/{kind}" Target="{target}"/>"#)
        })
        .collect::<String>();
    (
        "word/_rels/document.xml.rels",
        format!("<Relationships>{targets}</Relationships>"),
    )
}

fn paragraph(properties: &str, text: &str) -> String {
    format!("<w:p><w:pPr>{properties}</w:pPr><w:r><w:t>{text}</w:t></w:r></w:p>")
}

/// Builds the layout and the header and footer text of a document made of these parts.
fn document(
    context: &mut OfficeContext,
    entries: &[Entry],
) -> OfficeResult<(OfficeLayoutDto, String)> {
    document_window(context, entries, PageWindow::ONLY)
}

fn document_window(
    context: &mut OfficeContext,
    entries: &[Entry],
    window: PageWindow,
) -> OfficeResult<(OfficeLayoutDto, String)> {
    let mut writer = zip::ZipWriter::new(Cursor::new(Vec::new()));
    for (name, xml) in entries {
        writer
            .start_file(*name, zip::write::SimpleFileOptions::default())
            .expect("start ZIP entry");
        writer.write_all(xml.as_bytes()).expect("write ZIP entry");
    }
    let mut zip = ZipArchive::new(writer.finish().expect("finish ZIP")).expect("DOCX archive");
    let mut package = Package::open(context, &mut zip, "word/media/")?;
    let part = load_document(context, &mut zip, &mut package)?.expect("main part");
    let parts = parse_parts(context, &package, &part)?;
    let stories = header_footer_text(context, &package, &parts, &part)?;
    let layout =
        build_docx_layout(context, &package, &parts, &part, window)?.expect("document pages");
    Ok((layout, stories))
}

fn layout(entries: &[Entry]) -> OfficeLayoutDto {
    document(&mut OfficeContext::new(None), entries)
        .expect("DOCX layout")
        .0
}

fn paragraphs(blocks: &[OfficeBlockDto]) -> Vec<&OfficeParagraphDto> {
    blocks
        .iter()
        .filter_map(|block| block.paragraph.as_deref())
        .collect()
}

fn text(paragraph: &OfficeParagraphDto) -> String {
    paragraph.runs.iter().map(|run| run.text.as_str()).collect()
}

fn plain_text(xml: &str) -> String {
    let mut context = OfficeContext::new(None);
    let tree = XmlTree::parse(&mut context, xml).expect("document tree");
    wordprocessing_text(&context, tree.root()).expect("docx text")
}

#[test]
fn docx_pages_use_the_section_size_and_break_when_full() {
    let layout = layout(&[body(&format!(
        "{}{LETTER}",
        paragraph(r#"<w:spacing w:line="480" w:lineRule="exact"/>"#, "Line").repeat(30)
    ))]);

    // 9 inches of text hold 27 lines of a third of an inch.
    assert_eq!(layout.pages.len(), 2);
    assert_eq!(layout.total_page_count, 2);
    assert_eq!((layout.width, layout.height), (816.0, 1056.0));
    assert_eq!(layout.pages[0].margins, Some([96.0; 4]));
    assert_eq!(paragraphs(&layout.pages[0].blocks).len(), 27);
    assert_eq!(paragraphs(&layout.pages[1].blocks).len(), 3);
}

#[test]
fn docx_headers_footers_and_page_numbers_reach_every_page() {
    let (layout, stories) = document(
        &mut OfficeContext::new(None),
        &[
            relationships(&[("rId1", "header", "header1.xml"), ("rId2", "footer", "footer1.xml")]),
            ("word/header1.xml", format!("<w:hdr>{}</w:hdr>", paragraph("", "Confidential"))),
            (
                "word/footer1.xml",
                r#"<w:ftr><w:p><w:r><w:t xml:space="preserve">Page </w:t></w:r><w:fldSimple w:instr=" PAGE "><w:r><w:t>9</w:t></w:r></w:fldSimple></w:p></w:ftr>"#
                    .to_string(),
            ),
            body(&format!(
                r#"{}{}<w:sectPr><w:headerReference w:type="default" r:id="rId1"/><w:footerReference w:type="default" r:id="rId2"/></w:sectPr>"#,
                paragraph("", "First"),
                paragraph("<w:pageBreakBefore/>", "Second")
            )),
        ],
    )
    .expect("DOCX layout");

    let line = |blocks: &[OfficeBlockDto]| text(paragraphs(blocks)[0]);
    assert_eq!(layout.pages.len(), 2);
    assert_eq!(layout.pages[0].header_footer_distance, Some([48.0, 48.0]));
    assert_eq!(line(&layout.pages[1].header), "Confidential");
    assert_eq!(line(&layout.pages[0].footer), "Page 1");
    assert_eq!(line(&layout.pages[1].footer), "Page 2");
    assert!(stories.contains("header1.xml: Confidential"));
    assert!(stories.contains("footer1.xml: Page"));
}

#[test]
fn docx_layout_honors_cancellation() {
    let mut context = OfficeContext::new(Some(always_cancel));

    assert!(matches!(
        document(&mut context, &[body(&paragraph("", "x").repeat(128))]),
        Err(OfficeReadError::Cancelled)
    ));
}

#[test]
fn docx_page_break_before_adds_no_page_at_the_top_of_one() {
    let heading = |text: &str| paragraph("<w:pageBreakBefore/>", text);
    let content = format!(
        r#"{}<w:p><w:r><w:br w:type="page"/></w:r></w:p>{}{}"#,
        heading("One"),
        heading("Two"),
        heading("Three"),
    );
    let layout = layout(&[body(&content)]);
    let titles = layout
        .pages
        .iter()
        .map(|page| {
            paragraphs(&page.blocks)
                .into_iter()
                .map(text)
                .collect::<String>()
                .trim()
                .to_string()
        })
        .collect::<Vec<_>>();
    assert_eq!(titles, ["One", "Two", "Three"]);
}
