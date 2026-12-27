//! Slide content and its limits.
use super::super::super::super::MAX_OFFICE_LAYOUT_IMAGES;
use super::{
    item, layout, layout_window, one_slide, presentation, rels, runs, shape, slide, slide_text,
    words, OfficeContext, PageWindow, FRAME,
};

#[test]
fn ppt_cut_slide_is_read_again_with_a_fresh_node_budget() {
    let dense = "<p:sp/>".repeat(80);
    let entries = [
        presentation(),
        slide(1, &dense),
        slide(2, &(dense + &shape("", FRAME, &words("Second")))),
        slide(3, &shape("", FRAME, &words("Third"))),
    ];
    let read = |window| {
        let mut context = OfficeContext::new(None);
        context.remaining_xml_nodes = 150;
        layout_window(&mut context, &entries, window)
    };
    let first = read(PageWindow::FIRST);
    assert_eq!(first.pages.len(), 1);
    assert_eq!(first.represented_page_count, 3);
    assert_eq!(read(PageWindow::ONLY).represented_page_count, 1);

    let next = read(PageWindow::new(2, 2).unwrap());
    assert_eq!(next.pages.len(), 2);
    assert_eq!(next.pages[0].index, 2);
    assert_eq!(slide_text(&next.pages[0].items), "Second");
    assert_eq!(slide_text(&next.pages[1].items), "Third");
    assert!(!next.pages[0].simplified);
    let alone = read(PageWindow::new(2, 1).unwrap());
    assert_eq!(
        serde_json::to_value(&next.pages[0]).unwrap(),
        serde_json::to_value(&alone.pages[0]).unwrap()
    );
}

#[test]
fn ppt_cut_first_slide_keeps_readable_content_and_advances() {
    let first = shape("", FRAME, &words("Opening")) + &"<p:sp/>".repeat(150);
    let entries = [
        presentation(),
        slide(1, &first),
        slide(2, &shape("", FRAME, &words("Next"))),
    ];
    let mut context = OfficeContext::new(None);
    context.remaining_xml_nodes = 100;
    let layout = layout_window(&mut context, &entries, PageWindow::FIRST);
    assert_eq!(layout.pages.len(), 1);
    assert!(layout.pages[0].simplified);
    assert_eq!(slide_text(&layout.pages[0].items), "Opening");
    assert_eq!(layout.represented_page_count, 2);
}

#[test]
fn ppt_missing_first_slide_keeps_later_slides_reachable() {
    let entries = [
        super::entry(
            "ppt/presentation.xml",
            r#"<p:presentation><p:sldIdLst><p:sldId r:id="s1"/><p:sldId r:id="s2"/></p:sldIdLst></p:presentation>"#,
        ),
        rels(
            "ppt/presentation.xml",
            &[
                ("s1", "slide", "slides/slide1.xml"),
                ("s2", "slide", "slides/slide2.xml"),
            ],
        ),
        slide(2, &shape("", FRAME, &words("Next"))),
    ];
    let first = layout_window(
        &mut OfficeContext::new(None),
        &entries,
        PageWindow::new(1, 1).unwrap(),
    );
    assert!(first.pages[0].simplified);
    assert_eq!(first.represented_page_count, 2);
}

#[test]
fn ppt_groups_place_their_children() {
    let child = |properties: &str| {
        format!(
            r#"<p:sp><p:nvSpPr/><p:spPr>{properties}<a:prstGeom prst="rect"/><a:solidFill><a:srgbClr val="FF0000"/></a:solidFill></p:spPr></p:sp>"#
        )
    };
    let layout = one_slide(&format!(
        r#"<p:grpSp><p:nvGrpSpPr/><p:grpSpPr><a:xfrm flipH="1"><a:off x="952500" y="952500"/><a:ext cx="1905000" cy="952500"/><a:chOff x="0" y="0"/><a:chExt cx="952500" cy="952500"/></a:xfrm></p:grpSpPr>{}</p:grpSp>"#,
        child(
            r#"<a:xfrm rot="5400000"><a:off x="0" y="0"/><a:ext cx="95250" cy="95250"/></a:xfrm>"#
        )
    ));

    // The group is twice as wide as its own coordinates and mirrored: the left child ends up right.
    let child = item(&layout, 0);
    let center = (child.x + child.width / 2.0, child.y + child.height / 2.0);
    assert_eq!(center, (290.0, 105.0));
    assert!(child.flip_horizontal);
    assert_eq!(child.rotation.rem_euclid(360.0), 270.0);
}

#[test]
fn ppt_pictures_become_references_and_stay_within_the_image_budget() {
    let mut entries = vec![presentation()];
    let mut targets = Vec::new();
    let mut shapes = String::new();
    for index in 0..MAX_OFFICE_LAYOUT_IMAGES + 1 {
        entries.push((
            format!("ppt/media/image{index}.png"),
            b"not decoded here".to_vec(),
        ));
        targets.push((format!("rId{index}"), format!("../media/image{index}.png")));
        shapes.push_str(&format!(
            r#"<p:pic><p:nvPicPr/><p:blipFill><a:blip r:embed="rId{index}"/><a:srcRect l="25000"/></p:blipFill><p:spPr>{FRAME}</p:spPr></p:pic>"#
        ));
    }
    let targets = targets
        .iter()
        .map(|(id, target)| (id.as_str(), "image", target.as_str()))
        .collect::<Vec<_>>();
    entries.push(rels("ppt/slides/slide1.xml", &targets));
    entries.push(slide(1, &shapes));

    let layout = layout(&entries);

    let pictures = &layout.pages[0].items;
    assert_eq!(pictures.len(), MAX_OFFICE_LAYOUT_IMAGES);
    assert_eq!(pictures[0].kind, "image");
    assert_eq!(
        pictures[0].image_ref.as_deref(),
        Some("ppt/media/image0.png")
    );
    assert_eq!(pictures[0].image_byte_length, Some(16));
    assert_eq!(pictures[0].crop, Some([0.25, 0.0, 0.0, 0.0]));
}

#[test]
fn ppt_tables_keep_spans_fills_and_text() {
    let cell = |attributes: &str, text: &str, properties: &str| {
        format!("<a:tc {attributes}><a:txBody><a:bodyPr/>{}</a:txBody><a:tcPr>{properties}</a:tcPr></a:tc>", words(text))
    };
    let layout = one_slide(&format!(
        r#"<p:graphicFrame><p:nvGraphicFramePr/><p:xfrm><a:off x="0" y="0"/><a:ext cx="1905000" cy="952500"/></p:xfrm><a:graphic><a:graphicData><a:tbl><a:tblPr/><a:tblGrid><a:gridCol w="952500"/><a:gridCol w="952500"/></a:tblGrid>
           <a:tr h="476250">{}{}</a:tr><a:tr h="476250">{}{}</a:tr></a:tbl></a:graphicData></a:graphic></p:graphicFrame>"#,
        cell(
            r#"gridSpan="2""#,
            "Head",
            r#"<a:solidFill><a:srgbClr val="00FF00"/></a:solidFill>"#
        ),
        cell(r#"hMerge="1""#, "", ""),
        cell("", "Left", ""),
        cell("", "Right", ""),
    ));

    let table = item(&layout, 0).blocks[0].table.as_ref().expect("table");
    assert_eq!(table.column_widths, [100.0, 100.0]);
    assert_eq!(table.rows[0].min_height, 50.0);
    assert_eq!(table.rows[0].cells.len(), 1);
    assert_eq!(table.rows[0].cells[0].column_span, 2);
    assert_eq!(
        table.rows[0].cells[0].fill_color.as_deref(),
        Some("#00FF00")
    );
    assert_eq!(table.rows[1].cells[1].column, 1);
    assert_eq!(runs(&table.rows[1].cells[1].blocks)[0].0, "Right");
}
