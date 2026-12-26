//! Plain text of a document, for search and the fallback view.
use super::super::{extract_open_document_text, OfficeContext};
use super::{paragraph, plain_text};

#[test]
fn docx_text_extraction_marks_headings() {
    let text = plain_text(
        r#"<w:document><w:body>
            <w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:r><w:t>Overview</w:t></w:r></w:p>
            <w:p><w:pPr><w:pStyle w:val="Heading3"/></w:pPr><w:r><w:t>Details</w:t></w:r></w:p>
            <w:p><w:r><w:t>Body copy</w:t></w:r></w:p>
        </w:body></w:document>"#,
    );

    assert_eq!(text, "# Overview\n### Details\nBody copy");
}

#[test]
fn docx_text_extraction_formats_table_rows() {
    let row = |cells: [&str; 2]| {
        let cells = cells.map(|text| format!("<w:tc>{}</w:tc>", paragraph("", text)));
        format!("<w:tr>{}</w:tr>", cells.concat())
    };
    let text = plain_text(&format!(
        "<w:document><w:body><w:tbl>{}{}</w:tbl></w:body></w:document>",
        row(["Name", "Value"]),
        row(["Rows", "42"])
    ));

    assert_eq!(text, "| Name | Value |\n| Rows | 42 |");
}

#[test]
fn docx_text_extraction_marks_page_and_section_breaks() {
    let text = plain_text(
        r#"<w:document><w:body>
            <w:p><w:r><w:t>First page</w:t></w:r><w:r><w:br w:type="page"/></w:r><w:r><w:t>Second page</w:t></w:r></w:p>
            <w:sectPr/>
            <w:p><w:r><w:t>Next section</w:t></w:r></w:p>
        </w:body></w:document>"#,
    );

    assert!(text.contains("First page\n[page break]\nSecond page"));
    assert!(text.contains("[section break]\nNext section"));
}

#[test]
fn docx_text_extraction_marks_numbered_paragraphs_as_list_items() {
    let item = |text: &str| {
        paragraph(
            r#"<w:numPr><w:ilvl w:val="0"/><w:numId w:val="1"/></w:numPr>"#,
            text,
        )
    };

    assert_eq!(
        plain_text(&format!(
            "<w:document><w:body>{}{}</w:body></w:document>",
            item("First"),
            item("Second")
        )),
        "- First\n- Second"
    );
}

#[test]
fn open_document_text_keeps_paragraphs_and_headings() {
    let text = extract_open_document_text(
        &OfficeContext::new(None),
        r#"<office:document-content><office:body><office:text><text:h text:outline-level="1">Title</text:h><text:p>One<text:tab/>two &amp; <text:span>three</text:span></text:p></office:text></office:body></office:document-content>"#,
    )
    .expect("ODF text");

    assert!(text.contains("Title"));
    assert!(text.contains("One\ttwo & three"));
}
