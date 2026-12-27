use super::super::super::{OfficeContext, OfficeReadError};
use super::{parse_flag, XmlTree};

extern "C" fn always_cancel() -> bool {
    true
}

#[test]
fn tree_reads_names_attributes_and_kept_text() {
    let mut context = OfficeContext::new(None);
    let tree = XmlTree::parse(
        &mut context,
        r#"<w:p a:id="7" id="8"><w:r><w:rPr><w:b w:val="0"/></w:rPr><w:t>A &amp; B</w:t></w:r><w:r/></w:p>"#,
    )
    .expect("tree");
    let root = tree.root();

    assert!(root.is("p"));
    assert_eq!(root.children().count(), 2);
    assert_eq!(root.path(&["r", "t"]).expect("text").text(), "A & B");
    assert_eq!(
        root.path(&["r", "rPr", "b"])
            .and_then(|node| node.flag("val")),
        Some(false)
    );
    assert_eq!(root.prefixed_attr("id").as_deref(), Some("7"));
    assert!(root.descendant("missing").is_none());
}

#[test]
fn owned_trees_read_like_borrowed_ones_and_keep_only_decoded_text() {
    let xml = r#"<w:r><w:t>翻页 plain</w:t><w:t>A &lt; B &unknown; &#x4E2D;</w:t><w:t><![CDATA[1 < 2]]></w:t><w:t xml:space="preserve"> </w:t><w:t/></w:r>"#;
    let borrowed = XmlTree::parse(&mut OfficeContext::new(None), xml).expect("tree");
    let owned = XmlTree::parse_owned(&mut OfficeContext::new(None), xml.to_string()).expect("tree");

    let texts = |tree: &XmlTree<'_>| {
        tree.root()
            .children()
            .map(|node| node.text())
            .collect::<Vec<_>>()
    };
    let expected = ["翻页 plain", "A < B &unknown; 中", "1 < 2", " ", ""];
    assert_eq!(texts(&borrowed), expected);
    assert_eq!(texts(&owned), expected);
    let second = owned.root().children().nth(1).expect("second text");
    assert_eq!(owned.node(second.index()).text(), expected[1]);
    assert!(owned.decoded.iter().all(|text| !text.contains("plain")));
}

#[test]
fn tree_shares_one_node_budget_and_honors_cancellation() {
    let xml = format!("<r>{}</r>", "<a/>".repeat(600));
    let mut context = OfficeContext::new(None);
    context.remaining_xml_nodes = 1_000;

    let mut children = || {
        let tree = XmlTree::parse(&mut context, &xml).expect("tree");
        tree.root().children().count()
    };
    assert_eq!(children(), 600);
    assert!(
        (300..400).contains(&children()),
        "the second part gets what is left"
    );
    assert_eq!(children(), 0);
    assert!(matches!(
        XmlTree::parse(&mut OfficeContext::new(Some(always_cancel)), &xml),
        Err(OfficeReadError::Cancelled)
    ));
}

#[test]
fn tree_survives_malformed_and_very_deep_markup() {
    let mut context = OfficeContext::new(None);
    let _ = XmlTree::parse(&mut context, "<a><b></a></b><");
    let _ = XmlTree::parse(&mut context, "");
    let _ = XmlTree::parse(&mut context, &"<a>".repeat(50_000));
}

#[test]
fn flags_accept_every_office_spelling() {
    assert_eq!(parse_flag("1"), Some(true));
    assert_eq!(parse_flag("on"), Some(true));
    assert_eq!(parse_flag("true"), Some(true));
    assert_eq!(parse_flag("0"), Some(false));
    assert_eq!(parse_flag("off"), Some(false));
}
