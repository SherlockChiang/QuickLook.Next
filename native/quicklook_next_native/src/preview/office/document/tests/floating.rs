//! Objects that lie on the page instead of in the text.
use super::{body, layout, relationships};

#[test]
fn docx_floating_objects_use_shares_of_the_page_and_outer_edges() {
    let shape = |position: &str| {
        format!(
            r#"<w:p><w:r><w:drawing><wp:anchor behindDoc="0"><wp:simplePos x="0" y="0"/>{position}<wp:positionV relativeFrom="page"><wp:posOffset>0</wp:posOffset></wp:positionV><wp:extent cx="952500" cy="952500"/><wp:wrapNone/><a:graphic><a:graphicData><wps:wsp><wps:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="952500" cy="952500"/></a:xfrm><a:prstGeom prst="rect"/><a:solidFill><a:srgbClr val="FF0000"/></a:solidFill></wps:spPr></wps:wsp></a:graphicData></a:graphic></wp:anchor></w:drawing></w:r></w:p>"#
        )
    };
    let share = r#"<mc:AlternateContent><mc:Choice Requires="wp14"><wp:positionH relativeFrom="page"><wp14:pctPosHOffset>50000</wp14:pctPosHOffset></wp:positionH></mc:Choice><mc:Fallback><wp:positionH relativeFrom="page"><wp:posOffset>0</wp:posOffset></wp:positionH></mc:Fallback></mc:AlternateContent>"#;
    let outside =
        r#"<wp:positionH relativeFrom="page"><wp:align>outside</wp:align></wp:positionH>"#;
    let body = format!(
        r#"{}{}<w:p><w:r><w:br w:type="page"/></w:r></w:p>{}<w:sectPr><w:pgSz w:w="12240" w:h="15840"/></w:sectPr>"#,
        shape(share),
        shape(outside),
        shape(outside),
    );
    let layout = layout(&[self::body(&body)]);
    let places = layout
        .pages
        .iter()
        .map(|page| page.items.iter().map(|item| item.x).collect::<Vec<_>>())
        .collect::<Vec<_>>();
    assert_eq!(places, [vec![408.0, 716.0], vec![0.0]]);
}

#[test]
fn docx_left_hand_pages_follow_the_printed_number_and_mirror_margins() {
    let outside = r#"<w:p><w:r><w:drawing><wp:anchor behindDoc="1"><wp:positionH relativeFrom="page"><wp:align>outside</wp:align></wp:positionH><wp:positionV relativeFrom="page"><wp:align>top</wp:align></wp:positionV><wp:extent cx="952500" cy="952500"/><wp:wrapNone/><a:graphic><a:graphicData><wps:wsp><wps:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="952500" cy="952500"/></a:xfrm><a:prstGeom prst="rect"/><a:solidFill><a:srgbClr val="FF0000"/></a:solidFill></wps:spPr></wps:wsp></a:graphicData></a:graphic></wp:anchor></w:drawing></w:r></w:p>"#;
    let content = format!(
        r#"{outside}<w:p><w:r><w:br w:type="page"/></w:r></w:p>{outside}<w:sectPr><w:pgSz w:w="12240" w:h="15840"/><w:pgMar w:left="2880" w:right="1440" w:top="1440" w:bottom="1440"/><w:pgNumType w:start="0"/></w:sectPr>"#
    );
    let layout = layout(&[
        body(&content),
        relationships(&[("rId1", "settings", "settings.xml")]),
        (
            "word/settings.xml",
            "<w:settings><w:mirrorMargins/></w:settings>".to_string(),
        ),
    ]);
    let pages = layout
        .pages
        .iter()
        .map(|page| {
            let margins = page.margins.expect("margins");
            (page.items[0].x, margins[0], margins[2])
        })
        .collect::<Vec<_>>();
    assert_eq!(pages, [(0.0, 96.0, 192.0), (716.0, 192.0, 96.0)]);
}

#[test]
fn docx_tables_kept_at_the_page_bottom_leave_the_text_flow() {
    let layout = layout(&[body(
        r#"<w:tbl><w:tblPr><w:tblpPr w:horzAnchor="page" w:tblpXSpec="center" w:tblpYSpec="bottom"/></w:tblPr><w:tblGrid><w:gridCol w:w="2880"/></w:tblGrid><w:tr><w:tc><w:p><w:r><w:t>Footer</w:t></w:r></w:p></w:tc></w:tr></w:tbl><w:p><w:r><w:t>Text</w:t></w:r></w:p><w:sectPr><w:pgSz w:w="12240" w:h="15840"/></w:sectPr>"#,
    )]);
    let page = &layout.pages[0];
    assert_eq!(page.blocks.len(), 1);
    assert_eq!(page.items[0].kind, "table");
    assert_eq!(page.items[0].x, 312.0);
    assert!(page.items[0].y > 800.0);
}

#[test]
fn docx_text_keeps_clear_of_the_wrapping_outline_of_a_sidebar() {
    let layout = layout(&[body(
        r#"<w:p><w:r><w:drawing><wp:anchor behindDoc="1" distL="0"><wp:positionH relativeFrom="page"><wp:align>right</wp:align></wp:positionH><wp:positionV relativeFrom="page"><wp:align>top</wp:align></wp:positionV><wp:extent cx="3810000" cy="9525000"/><wp:wrapTight wrapText="bothSides"><wp:wrapPolygon><wp:start x="10800" y="0"/><wp:lineTo x="21600" y="21600"/></wp:wrapPolygon></wp:wrapTight><a:graphic><a:graphicData><wps:wsp><wps:spPr><a:xfrm><a:off x="0" y="0"/><a:ext cx="3810000" cy="9525000"/></a:xfrm><a:prstGeom prst="rect"/><a:solidFill><a:srgbClr val="FF0000"/></a:solidFill></wps:spPr></wps:wsp></a:graphicData></a:graphic></wp:anchor></w:drawing></w:r><w:r><w:t>Text</w:t></w:r></w:p><w:sectPr><w:pgSz w:w="12240" w:h="15840"/><w:pgMar w:left="1440" w:right="1440" w:top="1440" w:bottom="1440"/></w:sectPr>"#,
    )]);
    let page = &layout.pages[0];
    // The outline starts at 616 of 816, six more keep the text off it.
    assert_eq!(page.margins.expect("margins"), [96.0, 96.0, 206.0, 96.0]);
    assert_eq!(page.items[0].x, 416.0);
}
