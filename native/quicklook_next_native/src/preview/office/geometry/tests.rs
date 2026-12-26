use super::super::super::OfficeContext;
use super::super::xml::XmlTree;
use super::{outline, text_inset, Outline};

fn outline_of(geometry: &str) -> Option<Outline> {
    let mut context = OfficeContext::new(None);
    let xml = format!("<p:spPr>{geometry}</p:spPr>");
    let tree = XmlTree::parse(&mut context, &xml).expect("shape tree");
    outline(tree.root(), 200.0, 100.0)
}

fn path_of(geometry: &str) -> String {
    match outline_of(geometry) {
        Some(Outline::Path { data, .. }) => data,
        _ => panic!("{geometry} should be a path"),
    }
}

/// The App only accepts these characters before it hands a path to XAML.
fn is_safe(path: &str) -> bool {
    path.chars()
        .all(|ch| ch.is_ascii_digit() || "FMLCZ,.- ".contains(ch))
}

#[test]
fn preset_shapes_become_simple_outlines() {
    assert!(matches!(
        outline_of(r#"<a:prstGeom prst="rect"/>"#),
        Some(Outline::Rectangle)
    ));
    assert!(matches!(
        outline_of(r#"<a:prstGeom prst="ellipse"/>"#),
        Some(Outline::Ellipse)
    ));
    assert!(matches!(
        outline_of(r#"<a:prstGeom prst="line"/>"#),
        Some(Outline::Line)
    ));
    for preset in [
        "triangle",
        "rightArrow",
        "star5",
        "chevron",
        "wedgeRectCallout",
        "pie",
        "cloud",
        "heart",
    ] {
        let path = path_of(&format!(r#"<a:prstGeom prst="{preset}"/>"#));
        assert!(is_safe(&path) && path.contains('M'), "{preset}: {path}");
    }
}

#[test]
fn custom_geometry_scales_to_the_shape_and_evaluates_guides() {
    let path = path_of(
        r#"<a:custGeom><a:gdLst><a:gd name="half" fmla="*/ w 1 2"/></a:gdLst><a:pathLst><a:path w="20" h="10"><a:moveTo><a:pt x="0" y="0"/></a:moveTo><a:lnTo><a:pt x="20" y="10"/></a:lnTo><a:close/></a:path></a:pathLst></a:custGeom>"#,
    );

    assert!(is_safe(&path));
    assert!(
        path.contains("200,100") || path.contains("200 100"),
        "{path}"
    );
    assert!(path.ends_with('Z'));
}

#[test]
fn hostile_geometry_stays_bounded_and_finite() {
    let points = r#"<a:lnTo><a:pt x="1e308" y="nan"/></a:lnTo>"#.repeat(50_000);
    if let Some(Outline::Path { data, .. }) = outline_of(&format!(
        r#"<a:custGeom><a:gdLst><a:gd name="a" fmla="*/ a a 0"/><a:gd name="b" fmla="?: b"/></a:gdLst><a:pathLst><a:path w="0" h="0"><a:moveTo><a:pt x="a" y="b"/></a:moveTo>{points}</a:path></a:pathLst></a:custGeom>"#
    )) {
        assert!(is_safe(&data));
        assert!(data.len() <= super::MAX_PATH_CHARS);
    }
}

#[test]
fn text_stays_inside_round_shapes() {
    let mut context = OfficeContext::new(None);
    let tree = XmlTree::parse(
        &mut context,
        r#"<p:spPr><a:prstGeom prst="ellipse"/></p:spPr>"#,
    )
    .expect("tree");
    let inset = text_inset(tree.root());

    assert!(
        inset.iter().all(|share| (0.1..0.2).contains(share)),
        "{inset:?}"
    );
}
