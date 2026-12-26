//! Paragraphs, lists, tables and pictures in the text.
use super::{body, layout, paragraph, paragraphs, relationships, text, LETTER};

#[test]
fn docx_paragraphs_inherit_styles_and_theme_colors() {
    let layout = layout(&[
        relationships(&[("rId1", "styles", "styles.xml"), ("rId2", "theme", "theme/theme1.xml")]),
        (
            "word/styles.xml",
            r#"<w:styles><w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii="Georgia"/><w:sz w:val="24"/></w:rPr></w:rPrDefault></w:docDefaults>
               <w:style w:type="paragraph" w:styleId="Base"><w:pPr><w:jc w:val="center"/><w:spacing w:before="240"/></w:pPr><w:rPr><w:b/></w:rPr></w:style>
               <w:style w:type="paragraph" w:styleId="Heading1"><w:basedOn w:val="Base"/><w:rPr><w:color w:val="auto" w:themeColor="accent1"/><w:sz w:val="48"/></w:rPr></w:style></w:styles>"#
                .to_string(),
        ),
        (
            "word/theme/theme1.xml",
            r#"<a:theme><a:themeElements><a:clrScheme><a:accent1><a:srgbClr val="4F81BD"/></a:accent1></a:clrScheme></a:themeElements></a:theme>"#
                .to_string(),
        ),
        body(&format!(
            "{}{}{LETTER}",
            paragraph("", "Body"),
            paragraph(r#"<w:pStyle w:val="Heading1"/>"#, "Heading")
        )),
    ]);

    let found = paragraphs(&layout.pages[0].blocks);
    assert_eq!(found[0].runs[0].font_size, 16.0);
    assert_eq!(found[0].runs[0].font.as_deref(), Some("Georgia"));
    assert_eq!(found[0].alignment, None);
    assert_eq!(found[1].alignment, Some("center"));
    assert_eq!(found[1].space_before, 16.0);
    assert!(found[1].runs[0].bold);
    assert_eq!(found[1].runs[0].font_size, 32.0);
    assert_eq!(found[1].runs[0].color.as_deref(), Some("#4F81BD"));
}

#[test]
fn docx_numbering_counts_levels_and_restarts() {
    let item = |level: usize, text: &str| {
        paragraph(
            &format!(r#"<w:numPr><w:ilvl w:val="{level}"/><w:numId w:val="1"/></w:numPr>"#),
            text,
        )
    };
    let layout = layout(&[
        relationships(&[("rId1", "numbering", "numbering.xml")]),
        (
            "word/numbering.xml",
            r#"<w:numbering><w:abstractNum w:abstractNumId="7">
                 <w:lvl w:ilvl="0"><w:start w:val="1"/><w:numFmt w:val="decimal"/><w:lvlText w:val="%1."/><w:pPr><w:ind w:left="720" w:hanging="360"/></w:pPr></w:lvl>
                 <w:lvl w:ilvl="1"><w:start w:val="1"/><w:numFmt w:val="lowerLetter"/><w:lvlText w:val="%1.%2)"/></w:lvl>
               </w:abstractNum><w:num w:numId="1"><w:abstractNumId w:val="7"/></w:num></w:numbering>"#
                .to_string(),
        ),
        body(&format!(
            "{}{}{}{}{}{LETTER}",
            item(0, "One"),
            item(1, "One a"),
            item(1, "One b"),
            item(0, "Two"),
            item(1, "Two a")
        )),
    ]);

    let found = paragraphs(&layout.pages[0].blocks);
    let markers = found
        .iter()
        .map(|paragraph| {
            // Without a hanging indent the marker starts the text itself.
            let marker = paragraph.bullet.as_ref().unwrap_or(&paragraph.runs[0]);
            marker.text.split_whitespace().next().expect("marker")
        })
        .collect::<Vec<_>>();
    assert_eq!(markers, ["1.", "1.a)", "1.b)", "2.", "2.a)"]);
    assert_eq!((found[0].left, found[0].first_line), (48.0, -24.0));
}

#[test]
fn docx_tables_keep_spans_borders_and_shading() {
    let cell = |properties: &str, text: &str| {
        format!(
            "<w:tc><w:tcPr>{properties}</w:tcPr>{}</w:tc>",
            paragraph("", text)
        )
    };
    let layout = layout(&[body(&format!(
        r#"<w:tbl><w:tblPr><w:tblBorders><w:top w:val="single" w:sz="8" w:color="FF0000"/></w:tblBorders></w:tblPr>
             <w:tblGrid><w:gridCol w:w="1440"/><w:gridCol w:w="1440"/></w:tblGrid>
             <w:tr>{}{}</w:tr><w:tr>{}{}</w:tr></w:tbl><w:p/>{LETTER}"#,
        cell(
            r#"<w:vMerge w:val="restart"/><w:shd w:val="clear" w:fill="EEEEEE"/>"#,
            "Tall"
        ),
        cell("", "Top"),
        cell("<w:vMerge/>", ""),
        cell("", "Bottom"),
    ))]);

    let table = layout.pages[0].blocks[0].table.as_ref().expect("table");
    assert_eq!(table.column_widths, [96.0, 96.0]);
    let tall = &table.rows[0].cells[0];
    assert_eq!((tall.column, tall.row_span), (0, 2));
    assert_eq!(tall.fill_color.as_deref(), Some("#EEEEEE"));
    let top = tall.borders.as_ref().expect("borders")[1]
        .as_ref()
        .expect("top line");
    assert_eq!(top.color, "#FF0000");
    assert_eq!(table.rows[1].cells.len(), 1);
    assert_eq!(table.rows[1].cells[0].column, 1);
    assert_eq!(
        text(paragraphs(&table.rows[1].cells[0].blocks)[0]),
        "Bottom"
    );
}

#[test]
fn docx_inline_pictures_take_their_own_room() {
    let layout = layout(&[
        relationships(&[("rId5", "image", "media/image1.png")]),
        ("word/media/image1.png", "not decoded here".to_string()),
        body(&format!(
            r#"<w:p><w:r><w:drawing><wp:inline><wp:extent cx="952500" cy="476250"/><wp:docPr id="1" name="Picture 1" descr="A chart"/><a:graphic><a:graphicData><pic:pic><pic:blipFill><a:blip r:embed="rId5"/></pic:blipFill><pic:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="952500" cy="476250"/></a:xfrm></pic:spPr></pic:pic></a:graphicData></a:graphic></wp:inline></w:drawing></w:r></w:p>{LETTER}"#
        )),
    ]);

    let drawing = layout.pages[0].blocks[0].drawing.as_ref().expect("drawing");
    assert_eq!((drawing.width, drawing.height), (100.0, 50.0));
    assert_eq!(drawing.items[0].kind, "image");
    assert_eq!(
        drawing.items[0].image_ref.as_deref(),
        Some("word/media/image1.png")
    );
}

#[test]
fn docx_tables_survive_absurd_column_spans() {
    let cell = r#"<w:tc><w:tcPr><w:gridSpan w:val="99999999999999999999"/></w:tcPr><w:p><w:r><w:t>Wide</w:t></w:r></w:p></w:tc>"#;
    let layout = layout(&[body(&format!(
        "<w:tbl><w:tr>{cell}{cell}{cell}</w:tr></w:tbl>"
    ))]);
    let table = layout.pages[0].blocks[0].table.as_ref().expect("table");
    assert_eq!(table.column_widths.len(), 63);
    assert_eq!(table.rows[0].cells.len(), 1);
}
