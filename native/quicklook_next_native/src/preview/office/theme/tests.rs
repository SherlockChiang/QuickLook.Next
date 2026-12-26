use super::super::super::OfficeContext;
use super::super::xml::XmlTree;
use super::{safe_font_name, Color, ColorMap, Fill, Palette, Theme};

fn with_palette(xml: &str, check: impl Fn(Palette<'_>, super::XmlNode<'_>)) {
    let mut context = OfficeContext::new(None);
    let theme_tree = XmlTree::parse(
        &mut context,
        r#"<a:theme><a:themeElements><a:clrScheme><a:dk1><a:sysClr val="windowText" lastClr="000000"/></a:dk1><a:lt1><a:srgbClr val="FFFFFF"/></a:lt1><a:accent1><a:srgbClr val="4472C4"/></a:accent1></a:clrScheme></a:themeElements></a:theme>"#,
    )
    .expect("theme tree");
    let theme = Theme::parse("ppt/theme/theme1.xml", theme_tree.root());
    let map = ColorMap::default();
    let tree = XmlTree::parse(&mut context, xml).expect("fill tree");
    check(
        Palette {
            theme: &theme,
            map: &map,
            placeholder: Color::from_hex("00FF00"),
        },
        tree.root(),
    );
}

fn color_of(xml: &str) -> String {
    let result = std::cell::RefCell::new(String::new());
    with_palette(
        &format!("<a:solidFill>{xml}</a:solidFill>"),
        |palette, node| {
            *result.borrow_mut() = palette.color_in(node).expect("color").hex();
        },
    );
    result.into_inner()
}

#[test]
fn colors_resolve_scheme_names_and_modifiers() {
    assert_eq!(color_of(r#"<a:schemeClr val="tx1"/>"#), "#000000");
    assert_eq!(color_of(r#"<a:schemeClr val="phClr"/>"#), "#00FF00");
    // Office shows "Accent 1, Lighter 60%" as B4C7E7 or B4C6E7, depending on the version.
    let lighter = color_of(
        r#"<a:schemeClr val="accent1"><a:lumMod val="40000"/><a:lumOff val="60000"/></a:schemeClr>"#,
    );
    assert!(
        ["#B4C7E7", "#B4C6E7"].contains(&lighter.as_str()),
        "{lighter}"
    );
    assert_eq!(
        color_of(r#"<a:srgbClr val="FF0000"><a:alpha val="50000"/></a:srgbClr>"#),
        "#80FF0000"
    );
}

#[test]
fn gradients_sort_their_stops() {
    with_palette(
        r#"<a:gradFill><a:gsLst><a:gs pos="100000"><a:srgbClr val="000000"/></a:gs><a:gs pos="0"><a:srgbClr val="FFFFFF"/></a:gs></a:gsLst><a:lin ang="5400000"/></a:gradFill>"#,
        |palette, node| {
            let fill = palette.fill(node).expect("fill");
            let gradient = fill.gradient().expect("gradient");
            assert_eq!(gradient.angle, Some(90.0));
            assert_eq!(gradient.stops[0].color, "#FFFFFF");
            assert_eq!(gradient.stops[1].offset, 1.0);
            assert!(!matches!(fill, Fill::Solid(_)));
        },
    );
}

#[test]
fn font_names_cannot_name_files_or_uris() {
    assert_eq!(safe_font_name(" @微软雅黑 ").as_deref(), Some("微软雅黑"));
    assert_eq!(
        safe_font_name("Arial Narrow").as_deref(),
        Some("Arial Narrow")
    );
    for name in [
        "",
        "+mn-lt",
        r"\\server\share\font.ttf",
        "ms-appx:///font.ttf#Name",
        "https://example.com/font",
        "Arial, Evil",
    ] {
        assert_eq!(safe_font_name(name), None, "{name}");
    }
    assert_eq!(safe_font_name(&"x".repeat(500)), None);
}
