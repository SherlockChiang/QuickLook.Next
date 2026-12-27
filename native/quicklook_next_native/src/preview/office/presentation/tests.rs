use std::io::{Cursor, Write};

use zip::ZipArchive;

mod content;

use super::super::package::{json_length, MAX_OFFICE_LAYOUT_JSON_BYTES};
use super::{
    build_pptx_layout, normalize_ppt_slide_title, ppt_slide_summary, slide_text, OfficeBlockDto,
    OfficeContext, OfficeLayoutDto, OfficeLayoutItemDto, OfficeReadError, Package, PageWindow,
};

extern "C" fn always_cancel() -> bool {
    true
}

const RELATIONSHIPS: &str = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
const FRAME: &str =
    r#"<a:xfrm><a:off x="914400" y="457200"/><a:ext cx="7315200" cy="914400"/></a:xfrm>"#;

type Entry = (String, Vec<u8>);

fn entry(name: &str, xml: impl Into<String>) -> Entry {
    (name.to_string(), xml.into().into_bytes())
}

fn rels(part: &str, targets: &[(&str, &str, &str)]) -> Entry {
    let (folder, name) = part.rsplit_once('/').expect("part folder");
    let targets = targets
        .iter()
        .map(|(id, kind, target)| {
            format!(r#"<Relationship Id="{id}" Type="{RELATIONSHIPS}/{kind}" Target="{target}"/>"#)
        })
        .collect::<String>();
    entry(
        &format!("{folder}/_rels/{name}.rels"),
        format!("<Relationships>{targets}</Relationships>"),
    )
}

fn slide(index: usize, shapes: &str) -> Entry {
    entry(
        &format!("ppt/slides/slide{index}.xml"),
        format!("<p:sld><p:cSld><p:spTree>{shapes}</p:spTree></p:cSld></p:sld>"),
    )
}

fn presentation() -> Entry {
    entry(
        "ppt/presentation.xml",
        r#"<p:presentation><p:sldSz cx="9144000" cy="5143500"/></p:presentation>"#,
    )
}

/// A shape with a placeholder, position and paragraphs, all optional.
fn shape(placeholder: &str, frame: &str, paragraphs: &str) -> String {
    format!(
        "<p:sp><p:nvSpPr><p:nvPr>{placeholder}</p:nvPr></p:nvSpPr><p:spPr>{frame}</p:spPr>\
         <p:txBody><a:bodyPr/>{paragraphs}</p:txBody></p:sp>"
    )
}

fn frame(y: usize, height: usize) -> String {
    format!(r#"<a:xfrm><a:off x="0" y="{y}"/><a:ext cx="9144000" cy="{height}"/></a:xfrm>"#)
}

fn words(text: &str) -> String {
    format!("<a:p><a:r><a:t>{text}</a:t></a:r></a:p>")
}

fn archive(entries: &[Entry]) -> ZipArchive<Cursor<Vec<u8>>> {
    let mut writer = zip::ZipWriter::new(Cursor::new(Vec::new()));
    for (name, bytes) in entries {
        writer
            .start_file(name, zip::write::SimpleFileOptions::default())
            .expect("start ZIP entry");
        writer.write_all(bytes).expect("write ZIP entry");
    }
    ZipArchive::new(writer.finish().expect("finish ZIP")).expect("PPTX archive")
}

fn layout_with(context: &mut OfficeContext, entries: &[Entry]) -> OfficeLayoutDto {
    layout_window(context, entries, PageWindow::ONLY)
}

fn layout_window(
    context: &mut OfficeContext,
    entries: &[Entry],
    window: PageWindow,
) -> OfficeLayoutDto {
    let mut zip = archive(entries);
    let mut package = Package::open(context, &mut zip, "ppt/media/").expect("package");
    build_pptx_layout(context, &mut zip, &mut package, window)
        .expect("PPTX layout")
        .expect("presentation pages")
}

fn layout(entries: &[Entry]) -> OfficeLayoutDto {
    layout_with(&mut OfficeContext::new(None), entries)
}

fn one_slide(shapes: &str) -> OfficeLayoutDto {
    layout(&[presentation(), slide(1, shapes)])
}

fn runs(blocks: &[OfficeBlockDto]) -> Vec<(&str, f64, Option<&str>)> {
    blocks
        .iter()
        .filter_map(|block| block.paragraph.as_ref())
        .flat_map(|paragraph| &paragraph.runs)
        .map(|run| (run.text.as_str(), run.font_size, run.color.as_deref()))
        .collect()
}

fn item(layout: &OfficeLayoutDto, index: usize) -> &OfficeLayoutItemDto {
    &layout.pages[0].items[index]
}

#[test]
fn ppt_slides_arrive_in_windows_and_keep_their_place() {
    let mut entries = vec![presentation()];
    // Slide 120 is listed but missing from the package.
    let slides = (1..=150)
        .map(|index| format!(r#"<p:sldId id="{}" r:id="rId{index}"/>"#, 255 + index))
        .collect::<String>();
    entries[0].1 = format!(
        r#"<p:presentation firstSlideNum="5"><p:sldIdLst>{slides}</p:sldIdLst><p:sldSz cx="9144000" cy="5143500"/></p:presentation>"#
    )
    .into_bytes();
    let targets = (1..=150)
        .map(|index| (format!("rId{index}"), format!("slides/slide{index}.xml")))
        .collect::<Vec<_>>();
    let targets = targets
        .iter()
        .map(|(id, target)| (id.as_str(), "slide", target.as_str()))
        .collect::<Vec<_>>();
    entries.push(rels("ppt/presentation.xml", &targets));
    let number = r#"<a:p><a:fld type="slidenum"><a:t>0</a:t></a:fld></a:p>"#;
    entries.extend(
        (1..=150)
            .filter(|index| *index != 120)
            .map(|index| slide(index, &shape("", FRAME, number))),
    );
    let window = |first, count| {
        let window = PageWindow::new(first, count).expect("window");
        layout_window(&mut OfficeContext::new(None), &entries, window)
    };

    let first = layout_window(&mut OfficeContext::new(None), &entries, PageWindow::FIRST);
    assert!(first.pages.len() < 40);
    assert_eq!(first.represented_page_count, 150);
    assert_eq!(first.total_page_count, 150);
    assert!(!first.total_is_estimate);

    let later = window(119, 4);
    let indexes = later.pages.iter().map(|page| page.index);
    assert_eq!(indexes.collect::<Vec<_>>(), [119, 120, 121, 122]);
    assert_eq!(later.represented_page_count, 150);
    assert_eq!(slide_text(&later.pages[0].items), "123");
    assert!(
        later.pages[1].items.is_empty(),
        "the missing slide is blank"
    );
    assert_eq!(later.pages[1].title, "Slide 120");
    assert!(later.pages[1].simplified);
    assert!(window(120, 1).pages[0].simplified);
    assert_eq!(later.pages[1].width, later.pages[0].width);
    assert_eq!(slide_text(&later.pages[2].items), "125");

    assert_eq!(window(149, 20).pages.len(), 2);
    assert!(window(151, 20).pages.is_empty());
}

#[test]
fn ppt_slides_follow_the_presentation_order() {
    let layout = layout(&[
        entry(
            "ppt/presentation.xml",
            r#"<p:presentation><p:sldIdLst><p:sldId id="256" r:id="rId9"/><p:sldId id="257" r:id="rId2"/></p:sldIdLst></p:presentation>"#,
        ),
        rels(
            "ppt/presentation.xml",
            &[
                ("rId2", "slide", "slides/slide1.xml"),
                ("rId9", "slide", "slides/slide2.xml"),
            ],
        ),
        slide(1, &shape("", FRAME, &words("Written first"))),
        slide(2, &shape("", FRAME, &words("Shown first"))),
        slide(3, &shape("", FRAME, &words("Deleted"))),
    ]);

    let titles = layout.pages.iter().map(|page| page.title.as_str());
    assert_eq!(titles.collect::<Vec<_>>(), ["Shown first", "Written first"]);
    assert_eq!(layout.total_page_count, 2);
}

#[test]
fn ppt_text_keeps_paragraphs_breaks_and_run_styles() {
    let layout = one_slide(&shape(
        r#"<p:ph type="ctrTitle"/>"#,
        FRAME,
        r#"<a:p><a:r><a:rPr b="1" i="1" sz="2400"/><a:t>First</a:t></a:r><a:br/><a:r><a:t>line</a:t></a:r></a:p>
           <a:p><a:pPr algn="ctr"><a:buChar char="••"/></a:pPr><a:r><a:t>Second</a:t></a:r></a:p>"#,
    ));

    let item = item(&layout, 0);
    assert_eq!(item.placeholder_type.as_deref(), Some("ctrTitle"));
    let [first, second] = item.blocks.as_slice() else {
        panic!("two paragraphs");
    };
    let first = first.paragraph.as_ref().expect("paragraph");
    assert_eq!(first.runs[0].text, "First");
    assert!(first.runs[0].bold && first.runs[0].italic);
    assert_eq!(first.runs[0].font_size, 32.0);
    assert_eq!(first.runs[1].text, "\nline");
    let second = second.paragraph.as_ref().expect("paragraph");
    assert_eq!(second.alignment, Some("center"));
    assert_eq!(second.bullet.as_ref().expect("bullet").text, "•");
    assert_eq!(layout.pages[0].title, "First line • Second");
    assert_eq!(slide_text(&layout.pages[0].items), "First\nline\n• Second");
}

/// Two slides on one layout and master with a theme.
fn themed_deck(slide_shapes: &str) -> Vec<Entry> {
    vec![
        presentation(),
        rels(
            "ppt/slides/slide1.xml",
            &[("rId1", "slideLayout", "../slideLayouts/slideLayout1.xml")],
        ),
        rels(
            "ppt/slides/slide2.xml",
            &[("rId1", "slideLayout", "../slideLayouts/slideLayout1.xml")],
        ),
        entry(
            "ppt/slideLayouts/slideLayout1.xml",
            format!(
                "<p:sldLayout><p:cSld><p:spTree>{}</p:spTree></p:cSld></p:sldLayout>",
                shape("<p:ph/>", "", "")
            ),
        ),
        rels(
            "ppt/slideLayouts/slideLayout1.xml",
            &[("rId1", "slideMaster", "../slideMasters/slideMaster1.xml")],
        ),
        entry(
            "ppt/slideMasters/slideMaster1.xml",
            format!(
                r#"<p:sldMaster><p:cSld><p:bg><p:bgPr><a:solidFill><a:schemeClr val="bg2"/></a:solidFill></p:bgPr></p:bg><p:spTree>{}
                   <p:sp><p:nvSpPr/><p:spPr>{FRAME}<a:prstGeom prst="rect"/><a:solidFill><a:schemeClr val="accent1"/></a:solidFill></p:spPr></p:sp></p:spTree></p:cSld>
                   <p:clrMap bg1="lt1" tx1="dk1" bg2="lt2" tx2="dk2" accent1="accent1" accent2="accent2" accent3="accent3" accent4="accent4" accent5="accent5" accent6="accent6" hlink="hlink" folHlink="folHlink"/>
                   <p:txStyles><p:titleStyle><a:lvl1pPr algn="ctr"><a:defRPr sz="4400"><a:solidFill><a:schemeClr val="tx2"/></a:solidFill><a:latin typeface="+mj-lt"/></a:defRPr></a:lvl1pPr></p:titleStyle></p:txStyles></p:sldMaster>"#,
                shape(r#"<p:ph type="title"/>"#, FRAME, &words("Click to edit"))
            ),
        ),
        rels(
            "ppt/slideMasters/slideMaster1.xml",
            &[("rId1", "theme", "../theme/theme1.xml")],
        ),
        entry(
            "ppt/theme/theme1.xml",
            r#"<a:theme><a:themeElements><a:clrScheme><a:dk2><a:srgbClr val="1F497D"/></a:dk2><a:lt2><a:srgbClr val="EEECE1"/></a:lt2><a:accent1><a:srgbClr val="4F81BD"/></a:accent1></a:clrScheme><a:fontScheme><a:majorFont><a:latin typeface="Cambria"/></a:majorFont></a:fontScheme></a:themeElements></a:theme>"#,
        ),
        slide(1, slide_shapes),
        slide(2, slide_shapes),
    ]
}

#[test]
fn ppt_slides_inherit_place_style_and_artwork_from_their_master_once() {
    let entries = themed_deck(&shape("<p:ph/>", "", &words("Inherited title")));
    let mut context = OfficeContext::new(None);
    let budget = context.remaining_decompressed_bytes;

    let layout = layout_with(&mut context, &entries);

    assert_eq!(layout.pages.len(), 2);
    assert_eq!(
        layout.layers.len(),
        1,
        "both slides share the master's artwork"
    );
    let artwork = &layout.layers[0].items;
    assert_eq!(artwork.len(), 1, "a master's placeholders are not artwork");
    assert_eq!(artwork[0].fill_color.as_deref(), Some("#4F81BD"));
    for page in &layout.pages {
        assert_eq!(page.layer, Some(0));
        assert_eq!(page.title, "Inherited title");
        assert_eq!(page.background_color.as_deref(), Some("#EEECE1"));
        let title = &page.items[0];
        assert_eq!(title.placeholder_type.as_deref(), Some("title"));
        assert_eq!(
            (title.x, title.y, title.width, title.height),
            (96.0, 48.0, 768.0, 96.0)
        );
        let paragraph = title.blocks[0].paragraph.as_ref().expect("paragraph");
        assert_eq!(paragraph.alignment, Some("center"));
        assert_eq!(paragraph.runs[0].color.as_deref(), Some("#1F497D"));
        assert_eq!(paragraph.runs[0].font.as_deref(), Some("Cambria"));
    }
    assert_eq!(
        budget - context.remaining_decompressed_bytes,
        entries
            .iter()
            .map(|(_, bytes)| bytes.len() as u64)
            .sum::<u64>(),
        "shared layout/master parts must only consume the decompression budget once"
    );
}

#[test]
fn ppt_slides_can_hide_their_masters_artwork() {
    let mut entries = themed_deck("");
    let slide = entries.last_mut().expect("slide 2");
    slide.1 = br#"<p:sld showMasterSp="0"><p:cSld><p:spTree/></p:cSld></p:sld>"#.to_vec();

    let layout = layout(&entries);

    assert_eq!(layout.pages[0].layer, Some(0));
    assert_eq!(layout.pages[1].layer, None);
}

#[test]
fn ppt_vertical_title_is_retained_without_explicit_geometry() {
    let layout = one_slide(&shape(
        r#"<p:ph type="vertTitle"/>"#,
        "",
        &words("Vertical title"),
    ));

    assert_eq!(
        item(&layout, 0).placeholder_type.as_deref(),
        Some("vertTitle")
    );
    assert!(item(&layout, 0).width > 0.0);
    assert_eq!(layout.pages[0].title, "Vertical title");
}

#[test]
fn ppt_fallback_prefers_large_top_text_over_header_subtitle_and_footer() {
    let sized = |size: usize, text: &str| {
        format!(r#"<a:p><a:r><a:rPr sz="{size}"/><a:t>{text}</a:t></a:r></a:p>"#)
    };
    let shapes = [
        shape("", &frame(95_250, 190_500), &sized(1_000, "Small header")),
        shape(
            r#"<p:ph type="ftr"/>"#,
            &frame(0, 190_500),
            &sized(6_000, "Footer metadata"),
        ),
        shape(
            r#"<p:ph type="subTitle"/>"#,
            &frame(2_857_500, 457_200),
            &sized(1_800, "Lower subtitle"),
        ),
        shape("", &frame(476_250, 914_400), &sized(4_400, "Manual title")),
    ]
    .concat();

    assert_eq!(one_slide(&shapes).pages[0].title, "Manual title");
    assert_eq!(one_slide("").pages[0].title, "Slide 1");
}

#[test]
fn ppt_slide_summary_removes_one_multiline_title_occurrence() {
    let title = normalize_ppt_slide_title("Line one\nLine two").expect("title");
    let summary = ppt_slide_summary(&title, "Kicker\nLine one\nLine two\nBody");

    assert_eq!(summary, "Line one Line two\nKicker\nBody");
    assert_eq!(ppt_slide_summary("Only title", "Only title"), "Only title");
}

#[test]
fn ppt_layout_stops_before_its_json_outgrows_the_control_message() {
    let text = words(&"x".repeat(60_000)).repeat(20);
    let mut entries = vec![presentation()];
    entries.extend((1..=4).map(|index| slide(index, &shape("", FRAME, &text))));

    let layout = layout(&entries);

    assert!(layout.pages.len() < 4);
    assert_eq!(layout.total_page_count, 4);
    assert!(!layout.pages.is_empty());
    assert!(json_length(&layout) <= MAX_OFFICE_LAYOUT_JSON_BYTES);
}

#[test]
fn ppt_layout_honors_cancellation() {
    let mut zip = archive(&[presentation(), slide(1, "")]);
    let mut context = OfficeContext::new(Some(always_cancel));

    assert!(matches!(
        Package::open(&mut context, &mut zip, "ppt/media/").and_then(|mut package| {
            build_pptx_layout(&mut context, &mut zip, &mut package, PageWindow::FIRST)
        }),
        Err(OfficeReadError::Cancelled)
    ));
}
