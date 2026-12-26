//! Pages that arrive one window at a time.
use super::super::super::window::MAX_OFFICE_PAGES;
use super::{
    body, document_window, paragraph, paragraphs, relationships, text, Entry, OfficeContext,
    OfficeLayoutDto, PageWindow, LETTER,
};

const FOOTER: &str = r#"<w:ftr><w:p><w:fldSimple w:instr=" PAGE "><w:r><w:t>9</w:t></w:r></w:fldSimple><w:r><w:t>/</w:t></w:r><w:fldSimple w:instr=" NUMPAGES "><w:r><w:t>9</w:t></w:r></w:fldSimple></w:p></w:ftr>"#;

fn window(entries: &[Entry], window: PageWindow) -> OfficeLayoutDto {
    document_window(&mut OfficeContext::new(None), entries, window)
        .expect("DOCX layout")
        .0
}

fn pages_from(first: u32, count: u32) -> PageWindow {
    PageWindow::new(first, count).expect("window")
}

fn json(value: &impl serde::Serialize) -> String {
    serde_json::to_string(value).expect("JSON")
}

/// Headings that stay with their text, page breaks, and a landscape section in the middle.
fn mixed_document() -> Vec<Entry> {
    let mut content = String::new();
    for chapter in 0..12 {
        content.push_str(&paragraph(
            "<w:keepNext/><w:spacing w:before=\"400\"/>",
            "Heading",
        ));
        for index in 0..=30 + chapter * 3 {
            content.push_str(&paragraph(
                "",
                &format!("Line {index} of chapter {chapter}"),
            ));
        }
        if chapter % 4 == 1 {
            content.push_str(r#"<w:p><w:r><w:br w:type="page"/></w:r></w:p>"#);
        }
        if chapter % 5 == 2 {
            let size = if chapter == 7 {
                r#"w:w="15840" w:h="12240""#
            } else {
                r#"w:w="12240" w:h="15840""#
            };
            content.push_str(&format!(
                r#"<w:p><w:pPr><w:sectPr><w:footerReference w:type="default" r:id="rId1"/><w:pgSz {size}/></w:sectPr></w:pPr></w:p>"#
            ));
        }
    }
    content.push_str(r#"<w:sectPr><w:pgSz w:w="12240" w:h="15840"/></w:sectPr>"#);
    vec![
        relationships(&[("rId1", "footer", "footer1.xml")]),
        ("word/footer1.xml", FOOTER.to_string()),
        body(&content),
    ]
}

#[test]
fn docx_windows_show_the_same_pages_as_one_layout() {
    let entries = mixed_document();
    let whole = window(&entries, PageWindow::ONLY);
    let count = whole.pages.len();
    assert!(count > 12, "{count} pages");
    assert_eq!(whole.represented_page_count, count);
    assert_eq!(whole.total_page_count, count);
    assert!(!whole.total_is_estimate);

    let mut first = 1;
    for page in whole.pages.chunks(5) {
        let part = window(&entries, pages_from(first, 5));
        assert_eq!(json(&part.pages), json(&page));
        assert_eq!(part.pages[0].index, first as usize);
        assert_eq!(part.total_page_count, count);
        assert_eq!(json(&part.page_sizes), json(&whole.page_sizes));
        first += 5;
    }
    let footer = text(paragraphs(&whole.pages[1].footer)[0]);
    assert_eq!(footer, format!("2/{count}"));
}

#[test]
fn docx_layout_reports_the_size_of_every_page() {
    let layout = window(&mixed_document(), pages_from(1, 1));

    let sizes = layout
        .page_sizes
        .iter()
        .map(|size| (size.width, size.height))
        .collect::<Vec<_>>();
    assert_eq!(sizes, [(816.0, 1056.0), (1056.0, 816.0), (816.0, 1056.0)]);
    let count = layout
        .page_sizes
        .iter()
        .map(|size| size.count)
        .sum::<usize>();
    assert_eq!(count, layout.total_page_count);
}

#[test]
fn docx_first_response_estimates_the_length_of_long_documents() {
    let entries = [body(&format!(
        "{}{LETTER}",
        paragraph("<w:pageBreakBefore/>", "Page").repeat(700)
    ))];

    let first = window(&entries, PageWindow::FIRST);
    assert!(first.total_is_estimate);
    assert!(first.pages.len() < 40);
    assert!(first.represented_page_count < 700);
    assert!((650..750).contains(&first.total_page_count));

    let next = window(&entries, pages_from(first.pages.len() as u32 + 1, 8));
    assert!(!next.total_is_estimate);
    assert_eq!(next.pages.len(), 8);
    assert_eq!(next.pages[0].index, first.pages.len() + 1);
    assert_eq!(next.represented_page_count, 700);
    assert_eq!(next.total_page_count, 700);

    let last = window(&entries, pages_from(700, 8));
    assert_eq!(last.pages.len(), 1);
    assert!(window(&entries, pages_from(701, 8)).pages.is_empty());
}

#[test]
fn docx_page_count_leaves_out_empty_pages_at_the_end() {
    let entries = [body(&format!(
        r#"{}<w:p><w:r><w:br w:type="page"/><w:br w:type="page"/></w:r></w:p>"#,
        paragraph("", "Only page"),
    ))];

    let count = window(&entries, PageWindow::ONLY).total_page_count;
    assert!(count <= 2, "{count} pages");
    let past_the_end = window(&entries, pages_from(count as u32 + 1, 4));
    assert!(past_the_end.pages.is_empty());
    assert_eq!(past_the_end.total_page_count, count);
}

#[test]
fn docx_layout_stops_at_the_page_limit_and_says_so() {
    let page = r#"<w:p><w:r><w:br w:type="page"/></w:r></w:p>"#;
    let entries = [body(&format!(
        "{}{}",
        page.repeat(MAX_OFFICE_PAGES + 10),
        paragraph("", "Last")
    ))];

    let layout = window(&entries, pages_from(MAX_OFFICE_PAGES as u32, 4));
    assert_eq!(layout.represented_page_count, MAX_OFFICE_PAGES);
    assert_eq!(layout.page_limit, MAX_OFFICE_PAGES);
    assert!(layout.total_page_count > MAX_OFFICE_PAGES);
    assert!(!layout.total_is_estimate);
}

#[test]
fn docx_layout_says_when_the_document_had_too_many_elements() {
    let mut context = OfficeContext::new(None);
    context.remaining_xml_nodes = 400;
    let entries = [body(&paragraph("<w:pageBreakBefore/>", "Page").repeat(200))];

    let layout = document_window(&mut context, &entries, PageWindow::ONLY)
        .expect("DOCX layout")
        .0;

    assert!(layout.represented_page_count < 200);
    assert!(layout.total_page_count > layout.represented_page_count);
    assert!(!layout.total_is_estimate);
}
