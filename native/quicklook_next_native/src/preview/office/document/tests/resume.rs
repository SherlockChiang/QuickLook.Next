//! Windows of a document that stays open: they start where an earlier layout passed by.
use std::cell::Cell;

use super::super::super::super::OfficeReadError;
use super::{
    body, document_window, paragraph, paragraphs, prepare, relationships, text, Entry,
    OfficeContext, OfficeLayoutDto, PageWindow, WordDocument, LETTER,
};

const SHAPE: &str = r#"<w:drawing><wp:anchor behindDoc="0"><wp:positionH relativeFrom="page"><wp:align>outside</wp:align></wp:positionH><wp:positionV relativeFrom="paragraph"><wp:posOffset>0</wp:posOffset></wp:positionV><wp:extent cx="952500" cy="952500"/><wp:wrapNone/><a:graphic><a:graphicData><wps:wsp><wps:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="952500" cy="952500"/></a:xfrm><a:prstGeom prst="rect"/><a:solidFill><a:srgbClr val="FF0000"/></a:solidFill></wps:spPr></wps:wsp></a:graphicData></a:graphic></wp:anchor></w:drawing>"#;

thread_local! {
    /// How often this thread asked whether to stop, and after how many times the answer is yes.
    static POLLS: Cell<usize> = const { Cell::new(0) };
    static STOP_AFTER: Cell<usize> = const { Cell::new(usize::MAX) };
}

extern "C" fn poll() -> bool {
    POLLS.set(POLLS.get() + 1);
    POLLS.get() > STOP_AFTER.get()
}

fn open(entries: &[Entry]) -> WordDocument {
    prepare(&mut OfficeContext::new(None), entries).expect("document")
}

/// Lays out a window and says how many blocks that took.
fn laid_out(word: &mut WordDocument, window: PageWindow) -> (OfficeLayoutDto, usize) {
    POLLS.set(0);
    STOP_AFTER.set(usize::MAX);
    let layout = word
        .build_docx_layout(&OfficeContext::new(Some(poll)), window)
        .expect("DOCX layout")
        .expect("pages");
    (layout, POLLS.get())
}

fn pages_from(first: usize, count: u32) -> PageWindow {
    PageWindow::new(first as u32, count).expect("window")
}

fn json(value: &impl serde::Serialize) -> String {
    serde_json::to_string(value).expect("JSON")
}

/// Everything that has to carry over from one page to the next: list numbers, headings that move
/// on with their text, tables longer than a page, columns, page numbers, sizes and pictures.
fn long_document() -> Vec<Entry> {
    let item = |level: usize| {
        paragraph(
            &format!(
                r#"<w:numPr><w:ilvl w:val="{level}"/><w:numId w:val="1"/></w:numPr><w:spacing w:line="900" w:lineRule="exact"/>"#
            ),
            "Item",
        )
    };
    let section = |properties: &str| {
        format!(
            r#"<w:p><w:pPr><w:sectPr><w:headerReference w:type="default" r:id="rId2"/><w:footerReference w:type="default" r:id="rId3"/>{properties}</w:sectPr></w:pPr></w:p>"#
        )
    };
    let shape = format!("<w:p><w:r>{SHAPE}</w:r><w:r><w:t>Beside a shape</w:t></w:r></w:p>");
    let row = format!("<w:tr><w:tc>{}</w:tc></w:tr>", paragraph("", "Cell"));
    let mut content = String::new();
    for chapter in 0..96 {
        content.push_str(&paragraph("<w:keepNext/>", &format!("Chapter {chapter}")));
        for index in 0..24 + chapter / 4 {
            content.push_str(&item(index % 3));
        }
        content.push_str(&shape);
        if chapter % 7 == 3 {
            content.push_str(&format!("<w:tbl>{}</w:tbl>", row.repeat(70)));
        }
        match chapter % 12 {
            4 => content.push_str(&section(r#"<w:pgSz w:w="12240" w:h="15840"/>"#)),
            5 => content.push_str(&section(
                r#"<w:type w:val="continuous"/><w:pgSz w:w="12240" w:h="15840"/><w:cols w:num="2"/>"#,
            )),
            9 => content.push_str(&section(
                r#"<w:pgSz w:w="15840" w:h="12240"/><w:pgNumType w:start="5"/>"#,
            )),
            _ => {}
        }
    }
    vec![
        relationships(&[
            ("rId1", "numbering", "numbering.xml"),
            ("rId2", "header", "header1.xml"),
            ("rId3", "footer", "footer1.xml"),
        ]),
        (
            "word/numbering.xml",
            r#"<w:numbering><w:abstractNum w:abstractNumId="7"><w:lvl w:ilvl="0"><w:start w:val="1"/><w:numFmt w:val="decimal"/><w:lvlText w:val="%1."/></w:lvl><w:lvl w:ilvl="1"><w:start w:val="3"/><w:numFmt w:val="lowerRoman"/><w:lvlText w:val="%1.%2)"/></w:lvl><w:lvl w:ilvl="2"><w:start w:val="1"/><w:numFmt w:val="decimal"/><w:lvlRestart w:val="0"/><w:lvlText w:val="%1.%2.%3"/></w:lvl></w:abstractNum><w:num w:numId="1"><w:abstractNumId w:val="7"/></w:num></w:numbering>"#
                .to_string(),
        ),
        (
            "word/header1.xml",
            format!("<w:hdr>{}{}</w:hdr>", item(0), item(0)),
        ),
        (
            "word/footer1.xml",
            r#"<w:ftr><w:p><w:fldSimple w:instr=" PAGE "><w:r><w:t>9</w:t></w:r></w:fldSimple><w:r><w:t>/</w:t></w:r><w:fldSimple w:instr=" NUMPAGES "><w:r><w:t>9</w:t></w:r></w:fldSimple></w:p></w:ftr>"#
                .to_string(),
        ),
        body(&format!("{content}{LETTER}")),
    ]
}

#[test]
fn docx_windows_of_an_open_document_match_those_of_a_new_one() {
    let entries = long_document();
    let mut word = open(&entries);
    let count = laid_out(&mut word, pages_from(1, 1)).0.total_page_count;
    assert!(count > 200, "{count} pages");

    // Onwards, straight to the end, back again, to and fro, and past the end.
    let forward = (0..5).map(|step| 1 + step * 16);
    let backward = (0..6).map(|step| count - 15 - step * 16);
    let jumps = [count / 2, 3, count - 70, 65, 64, 129, count, count + 1];
    for first in forward.chain(backward).chain(jumps) {
        let window = pages_from(first, 16);
        let kept = laid_out(&mut word, window).0;
        let new = document_window(&mut OfficeContext::new(None), &entries, window)
            .expect("DOCX layout")
            .0;
        assert_eq!(json(&kept), json(&new), "pages from {first}");
    }

    let last = laid_out(&mut word, pages_from(count, 1)).0;
    let footer = text(paragraphs(&last.pages[0].footer)[0]);
    assert!(footer.ends_with(&format!("/{count}")), "{footer}");
}

#[test]
fn docx_checkpoints_leave_nothing_of_a_page_behind() {
    // What follows a page break in its own paragraph: a shape, or text for a column.
    let broken = |after: &str| {
        format!(r#"<w:p><w:r><w:t>End</w:t></w:r><w:r><w:br w:type="page"/></w:r>{after}</w:p>"#)
    };
    let shape = broken(&format!("<w:r>{SHAPE}</w:r>"));
    let column = broken("<w:r><w:t>Column</w:t></w:r>");
    let columns = r#"<w:sectPr><w:cols w:num="2"/></w:sectPr>"#;
    for content in [
        format!("{}{LETTER}", shape.repeat(90)),
        format!("{}{columns}", column.repeat(90)),
    ] {
        let entries = [body(&content)];
        let mut word = open(&entries);
        laid_out(&mut word, pages_from(1, 1));
        let kept = laid_out(&mut word, pages_from(65, 8)).0;
        let new = laid_out(&mut open(&entries), pages_from(65, 8)).0;
        assert_eq!(kept.pages.len(), 8);
        assert_eq!(json(&kept), json(&new));
    }
}

#[test]
fn docx_windows_of_an_open_document_lay_out_only_nearby_pages() {
    let page = format!(
        "{}{}",
        paragraph("<w:pageBreakBefore/>", "Page"),
        paragraph("", "Text")
    );
    let mut word = open(&[body(&format!("{}{LETTER}", page.repeat(1_000)))]);

    let (first, all) = laid_out(&mut word, pages_from(17, 16));
    assert_eq!(first.total_page_count, 1_000);
    assert!(all >= 2_000, "{all} blocks");
    for first in [33, 500, 484, 985, 1, 700] {
        let (layout, blocks) = laid_out(&mut word, pages_from(first, 16));
        assert_eq!(layout.pages[0].index, first);
        assert_eq!(layout.pages.len(), 16);
        assert_eq!(layout.total_page_count, 1_000);
        // Up to the next checkpoint and through the window, two blocks a page.
        assert!(
            blocks <= (64 + 16 + 2) * 2,
            "{blocks} blocks for page {first}"
        );
    }
}

#[test]
fn docx_cancelled_windows_leave_an_open_document_intact() {
    let entries = long_document();
    let mut word = open(&entries);
    for stop_after in [0, 700, 2_500] {
        POLLS.set(0);
        STOP_AFTER.set(stop_after);
        let result = word.build_docx_layout(&OfficeContext::new(Some(poll)), pages_from(150, 4));
        assert!(matches!(result, Err(OfficeReadError::Cancelled)));
    }

    // The next layout goes on from what the last one reached.
    let (kept, blocks) = laid_out(&mut word, pages_from(150, 4));
    let (new, all) = laid_out(&mut open(&entries), pages_from(150, 4));
    assert_eq!(json(&kept), json(&new));
    assert!(blocks + 500 < all, "{blocks} of {all} blocks");
}
