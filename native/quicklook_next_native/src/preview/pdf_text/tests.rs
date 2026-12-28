use std::io::Cursor;

use lopdf::{dictionary, Dictionary, Document, Object, ObjectId, Stream};
use serde_json::Value;

use super::{
    close_pdf_document, open_pdf_document, pdf_document_info, pdf_document_pages,
    render_pdf_text_reader, MAX_PDF_TEXT_INPUT_BYTES, MAX_PDF_TEXT_PAGE_BYTES,
};
use crate::preview::ReaderPreviewError;

extern "C" fn cancelled() -> bool {
    true
}

/// A document whose pages use the fonts F1 (Courier) and F2 (Helvetica).
struct Paper {
    document: Document,
    root: ObjectId,
    resources: Dictionary,
    pages: Vec<ObjectId>,
}

impl Paper {
    fn new() -> Self {
        let mut document = Document::with_version("1.5");
        let root = document.new_object_id();
        let mut fonts = Dictionary::new();
        for (name, base) in [("F1", "Courier"), ("F2", "Helvetica")] {
            let font = document.add_object(dictionary! {
                "Type" => "Font",
                "Subtype" => "Type1",
                "BaseFont" => base,
                "Encoding" => "WinAnsiEncoding",
            });
            fonts.set(name, font);
        }
        Self {
            document,
            root,
            resources: dictionary! { "Font" => fonts },
            pages: Vec::new(),
        }
    }

    fn page(&mut self, content: &[u8]) -> ObjectId {
        self.page_with(content, Dictionary::new())
    }

    fn page_with(&mut self, content: &[u8], extra: Dictionary) -> ObjectId {
        let content = self
            .document
            .add_object(Stream::new(Dictionary::new(), content.to_vec()));
        let mut page = dictionary! {
            "Type" => "Page",
            "Parent" => self.root,
            "Contents" => content,
        };
        page.extend(&extra);
        let page = self.document.add_object(page);
        self.pages.push(page);
        page
    }

    fn add_resource(&mut self, category: &str, name: &str, object: impl Into<Object>) {
        let id = self.document.add_object(object);
        if self.resources.get(category.as_bytes()).is_err() {
            self.resources.set(category, Dictionary::new());
        }
        self.resources
            .get_mut(category.as_bytes())
            .and_then(Object::as_dict_mut)
            .expect("category")
            .set(name, id);
    }

    fn save(self) -> Vec<u8> {
        self.save_with(Dictionary::new())
    }

    fn save_with(mut self, catalog: Dictionary) -> Vec<u8> {
        let kids: Vec<Object> = self.pages.iter().map(|page| (*page).into()).collect();
        self.document.objects.insert(
            self.root,
            Object::Dictionary(dictionary! {
                "Type" => "Pages",
                "Count" => kids.len() as i64,
                "Kids" => kids,
                "Resources" => self.resources,
                "MediaBox" => vec![0.into(), 0.into(), 600.into(), 800.into()],
            }),
        );
        let mut root = dictionary! { "Type" => "Catalog", "Pages" => self.root };
        root.extend(&catalog);
        let root = self.document.add_object(root);
        self.document.trailer.set("Root", root);
        let mut output = Cursor::new(Vec::new());
        self.document.save_to(&mut output).expect("save pdf");
        output.into_inner()
    }
}

/// An open document, which ends with the test.
struct Open(u64);

impl Open {
    fn new(bytes: &[u8]) -> Self {
        // Tests run beside each other and share the few places for open documents.
        for _ in 0..2_000 {
            match open_pdf_document(Cursor::new(bytes), bytes.len() as u64, None) {
                Ok(id) => return Self(id),
                Err(ReaderPreviewError::LimitExceeded) => {
                    std::thread::sleep(std::time::Duration::from_millis(5));
                }
                Err(error) => panic!("open pdf: {error:?}"),
            }
        }
        panic!("no place for another document");
    }

    fn pages(&self, first: u32, count: u32) -> Value {
        let json = pdf_document_pages(self.0, first, count, None).expect("pages");
        serde_json::from_str(&json).expect("pages json")
    }

    fn info(&self) -> Value {
        serde_json::from_str(&pdf_document_info(self.0).expect("info")).expect("info json")
    }
}

impl Drop for Open {
    fn drop(&mut self) {
        close_pdf_document(self.0);
    }
}

fn only_page(content: &[u8]) -> Value {
    let mut paper = Paper::new();
    paper.page(content);
    first_page(paper)
}

fn first_page(paper: Paper) -> Value {
    Open::new(&paper.save()).pages(0, 1)[0].take()
}

fn search_text(bytes: &[u8]) -> Value {
    let json = render_pdf_text_reader(Cursor::new(bytes), bytes.len() as u64, None)
        .expect("extract pdf text");
    serde_json::from_str(&json).expect("parse model")
}

#[test]
fn extracts_bounded_text_with_page_mapping() {
    let mut paper = Paper::new();
    paper.page(b"BT /F1 16 Tf 72 720 Td (Alpha needle) Tj ET");
    paper.page(b"BT /F1 16 Tf 72 720 Td (Beta needle) Tj 0 -20 Td (more) Tj ET");
    let bytes = paper.save();
    let model = search_text(&bytes);
    assert_eq!(model["status"], "ready");
    assert_eq!(model["pageCount"], 2);
    assert_eq!(model["pages"][0]["pageIndex"], 0);
    assert_eq!(model["pages"][0]["text"], "Alpha needle");
    assert_eq!(model["pages"][1]["pageIndex"], 1);

    // Places in the search text are places in the text of a page.
    let pages = Open::new(&bytes).pages(0, 8);
    assert_eq!(pages.as_array().map(Vec::len), Some(2));
    assert_eq!(pages[1]["text"], "Beta needle\nmore");
    assert_eq!(pages[1]["text"], model["pages"][1]["text"]);
    assert_eq!(pages[1]["lines"][1]["start"], 12);
}

#[test]
fn rejects_oversized_or_cancelled_inputs_before_parsing() {
    let nothing = || Cursor::new(Vec::<u8>::new());
    assert!(matches!(
        render_pdf_text_reader(nothing(), MAX_PDF_TEXT_INPUT_BYTES + 1, None),
        Err(ReaderPreviewError::LimitExceeded)
    ));
    assert!(matches!(
        open_pdf_document(nothing(), MAX_PDF_TEXT_INPUT_BYTES + 1, None),
        Err(ReaderPreviewError::LimitExceeded)
    ));
    assert!(matches!(
        render_pdf_text_reader(nothing(), 0, Some(cancelled)),
        Err(ReaderPreviewError::Cancelled)
    ));
    assert!(matches!(
        open_pdf_document(nothing(), 0, Some(cancelled)),
        Err(ReaderPreviewError::Cancelled)
    ));
}

#[test]
fn rejects_malformed_pdf() {
    assert!(matches!(
        render_pdf_text_reader(Cursor::new(b"%PDF-broken"), 11, None),
        Err(ReaderPreviewError::Malformed)
    ));
}

#[test]
fn byte_limits_keep_whole_lines() {
    let line = [b"(".as_slice(), &b"\xE9".repeat(400), b") '"].concat();
    let content = [b"BT /F1 1 Tf 2 TL 5 790 Td ".to_vec(), line.repeat(300)].concat();
    let page = only_page(&content);
    let text = page["text"].as_str().expect("text");
    assert_eq!(page["truncated"], true);
    assert!(text.len() <= MAX_PDF_TEXT_PAGE_BYTES);
    assert!(text.lines().all(|line| line.chars().count() == 400));
    // Every UTF-16 code unit but the line breaks has a place.
    let lines = page["lines"].as_array().expect("lines");
    let places: usize = lines
        .iter()
        .map(|l| l["advances"].as_array().map_or(0, Vec::len))
        .sum();
    assert_eq!(places + lines.len() - 1, text.encode_utf16().count());
}

#[test]
fn answers_with_much_text_end_early() {
    let line = [b"(".as_slice(), &b"x".repeat(200), b") '"].concat();
    let content = [b"BT /F1 1 Tf 2 TL 5 790 Td ".to_vec(), line.repeat(310)].concat();
    let mut paper = Paper::new();
    for _ in 0..6 {
        paper.page(&content);
    }
    let open = Open::new(&paper.save());
    let first = open.pages(0, 6);
    assert_eq!(first.as_array().map(Vec::len), Some(4));
    assert!(first.to_string().len() < 2 * 1024 * 1024);
    assert_eq!(open.pages(4, 6)[1]["pageIndex"], 5);
}

#[test]
fn places_follow_the_text_state() {
    // Courier is 0.6 wide: 12 points, half as wide, one more after each letter and two after spaces.
    let page = only_page(b"BT /F1 20 Tf 50 Tz 1 Tc 2 Tw 100 700 Td (a b) Tj [(c) -500 (d)] TJ ET");
    assert_eq!(
        (&page["width"], &page["height"]),
        (&600.0.into(), &800.0.into())
    );
    assert_eq!(page["text"], "a bc d");
    let line = &page["lines"][0];
    assert_eq!(line["x"], 10_000);
    // The top is an ascent of 0.85 above the base line, 100 points below the top of the page.
    assert_eq!(line["y"], 10_000 - 1_700);
    assert_eq!(line["height"], 2_140);
    assert_eq!(
        line["advances"],
        serde_json::json!([650, 750, 650, 650, 500, 650])
    );
    assert!(line.get("direction").is_none());
}

#[test]
fn turned_and_cropped_pages_are_measured_as_they_are_shown() {
    let content = b"BT /F1 10 Tf 1 0 0 1 110 220 Tm (x) Tj 1 0 0 1 20 220 Tm (cut off) Tj ET";
    // The visible part starts at 100, 200 and is 300 wide and 400 high.
    for (turn, size, corner, direction) in [
        (0, [300.0, 400.0], [1_000, 38_000 - 850], None),
        (90, [400.0, 300.0], [2_000 + 850, 1_000], Some([0, 10_000])),
        (
            180,
            [300.0, 400.0],
            [29_000, 2_000 + 850],
            Some([-10_000, 0]),
        ),
        (
            -90,
            [400.0, 300.0],
            [38_000 - 850, 29_000],
            Some([0, -10_000]),
        ),
    ] {
        let mut paper = Paper::new();
        paper.page_with(
            content,
            dictionary! {
                "CropBox" => vec![100.into(), 200.into(), 400.into(), 600.into()],
                "Rotate" => turn,
            },
        );
        let page = first_page(paper);
        assert_eq!(page["text"], "x", "turned by {turn}");
        assert_eq!([&page["width"], &page["height"]], [&size[0], &size[1]]);
        let line = &page["lines"][0];
        assert_eq!(
            [&line["x"], &line["y"]],
            [&corner[0], &corner[1]],
            "turned by {turn}"
        );
        let expected = direction.map_or(Value::Null, |d| serde_json::json!(d));
        assert_eq!(line["direction"], expected);
    }
}

#[test]
fn forms_are_followed_but_not_for_ever() {
    let mut paper = Paper::new();
    let form = paper.document.new_object_id();
    paper.document.objects.insert(
        form,
        Object::Stream(Stream::new(
            dictionary! {
                "Subtype" => "Form",
                "Matrix" => vec![1.into(), 0.into(), 0.into(), 1.into(), 50.into(), 0.into()],
                "Resources" => dictionary! { "XObject" => dictionary! { "Again" => form } },
            },
            b"BT /F1 10 Tf 10 100 Td (in a form) Tj ET /Again Do".to_vec(),
        )),
    );
    paper.add_resource("XObject", "Form", Object::Reference(form));
    paper.page(b"q /Form Do Q BT /F1 10 Tf 10 50 Td (after) Tj ET");
    let page = first_page(paper);
    let text = page["text"].as_str().expect("text");
    assert_eq!(text.matches("in a form").count(), 8);
    assert!(text.ends_with("after"));
    assert_eq!(page["lines"][0]["x"], 6_000);
}

#[test]
fn text_given_for_glyphs_replaces_them() {
    let mut paper = Paper::new();
    paper.add_resource(
        "Properties",
        "P1",
        dictionary! { "ActualText" => Object::string_literal(b"\xFE\xFF\x00f\x00i".to_vec()) },
    );
    paper.page(
        b"BT /F1 10 Tf 10 700 Td (a) Tj /Span <</ActualText (bcd)>> BDC (?!) Tj EMC (e) Tj \
          /Span /P1 BDC (#) Tj EMC /Span <</ActualText ()>> BDC (...) Tj EMC (g) Tj ET",
    );
    let page = first_page(paper);
    assert_eq!(page["text"], "abcdefi g");
    assert_eq!(page["lines"][0]["advances"][1], 400);
}

#[test]
fn fonts_tell_what_their_codes_mean() {
    let mut paper = Paper::new();
    let unicode = b"1 begincodespacerange <0000> <FFFF> endcodespacerange \
        2 beginbfchar <0001> <4E2D> <0002> <2F42> endbfchar";
    let unicode = paper
        .document
        .add_object(Stream::new(Dictionary::new(), unicode.to_vec()));
    let composite = |encoding: &str, widths: Vec<Object>| {
        dictionary! {
            "Type" => "Font",
            "Subtype" => "Type0",
            "Encoding" => encoding,
            "DescendantFonts" => vec![Object::Dictionary(dictionary! {
                "Type" => "Font",
                "Subtype" => "CIDFontType2",
                "W" => widths,
            })],
        }
    };
    let mut chinese = composite(
        "Identity-H",
        vec![
            1.into(),
            vec![Object::from(500)].into(),
            2.into(),
            3.into(),
            800.into(),
        ],
    );
    chinese.set("ToUnicode", unicode);
    paper.add_resource("Font", "Chinese", chinese);
    paper.add_resource("Font", "Old", composite("GBK-EUC-H", Vec::new()));
    paper.add_resource("Font", "Upright", composite("UniGB-UCS2-V", Vec::new()));
    paper.add_resource(
        "Font",
        "Named",
        dictionary! {
            "Type" => "Font",
            "Subtype" => "Type3",
            "FontMatrix" => vec![Object::from(0.01), 0.into(), 0.into(), Object::from(0.01), 0.into(), 0.into()],
            "FirstChar" => 1,
            "Widths" => vec![50.into(), 60.into(), 70.into(), 80.into()],
            "Encoding" => dictionary! {
                "Differences" => vec![
                    1.into(), "eacute".into(), "f_i.alt".into(), "uni4E2D".into(), "nobodyknows".into(),
                ],
            },
        },
    );
    paper.page(
        b"BT 1 0 0 1 10 700 Tm /Chinese 10 Tf <000100020003> Tj \
          1 0 0 1 10 600 Tm /Old 10 Tf <41D6D0CEC4> Tj \
          1 0 0 1 10 500 Tm /Named 10 Tf <01020304> Tj \
          1 0 0 1 300 400 Tm /Upright 10 Tf <4E2D6587> Tj ET",
    );
    let page = first_page(paper);
    assert_eq!(page["text"], "中文\nA中文\néfi中\n中文");
    let advances = |line: usize| &page["lines"][line]["advances"];
    assert_eq!(advances(0), &serde_json::json!([500, 800]));
    assert_eq!(advances(1), &serde_json::json!([500, 1_000, 1_000]));
    assert_eq!(advances(2), &serde_json::json!([500, 300, 300, 700]));
    assert_eq!(advances(3), &serde_json::json!([1_000, 1_000]));
    let upright = &page["lines"][3];
    assert_eq!(upright["direction"], serde_json::json!([0, 10_000]));
    assert_eq!([&upright["x"], &upright["y"]], [&30_500, &40_000]);
}

#[test]
fn a_damaged_page_does_not_hide_the_others() {
    let mut paper = Paper::new();
    paper.page(b"BT /F1 10 Tf 10 700 Td (first) Tj ET");
    let too_long = b"0 g ".repeat(2_200_000);
    paper.page(&too_long);
    paper.page(b"BT /F1 10 Tf 10 700 Td [(last) ) >> /None 7 Tf 1 0 0");
    paper.page(b"BT /F1 10 Tf 10 700 Td (last) Tj /None Do /None gs (unfinished");
    let bytes = paper.save();
    let model = search_text(&bytes);
    assert_eq!(model["status"], "partial");
    assert_eq!(model["failedPages"], 1);
    assert_eq!(model["truncated"], true);
    let pages = Open::new(&bytes).pages(0, 4);
    assert_eq!(pages[0]["text"], "first");
    assert_eq!(pages[1]["failed"], true);
    assert_eq!(pages[3]["text"], "last");
}

#[test]
fn outlines_lead_to_pages() {
    let mut paper = Paper::new();
    let pages = [paper.page(b""), paper.page(b"")];
    let far = paper.document.add_object(dictionary! {
        "Names" => vec![
            Object::string_literal("chapter 2"),
            Object::Dictionary(dictionary! {
                "D" => vec![pages[1].into(), "XYZ".into(), 0.into(), 750.into(), Object::Null],
            }),
        ],
        "Limits" => vec![Object::string_literal("c"), Object::string_literal("d")],
    });
    let other = paper.document.add_object(dictionary! {
        "Limits" => vec![Object::string_literal("x"), Object::string_literal("z")],
    });
    let ids: Vec<ObjectId> = (0..5).map(|_| paper.document.new_object_id()).collect();
    let action = |kind: &str| {
        dictionary! { "S" => kind, "D" => Object::string_literal("chapter 2") }
    };
    let items = [
        dictionary! {
            "Title" => Object::string_literal(b"\xFE\xFF\x4E\x00\x00 \x00a".to_vec()),
            "Dest" => vec![pages[0].into(), "Fit".into()],
            "First" => ids[1],
            "Next" => ids[2],
            "Count" => 1,
        },
        dictionary! { "Title" => Object::string_literal("1.1"), "A" => action("GoTo") },
        dictionary! {
            "Title" => Object::string_literal("elsewhere"),
            "A" => action("GoToR"),
            "Next" => ids[3],
        },
        // The list leads back to its beginning.
        dictionary! {
            "Title" => Object::string_literal("unknown"),
            "Dest" => Object::string_literal("yes"),
            "Next" => ids[0],
        },
    ];
    for (id, item) in ids.iter().zip(items) {
        paper.document.objects.insert(*id, Object::Dictionary(item));
    }
    let bytes = paper.save_with(dictionary! {
        "Outlines" => dictionary! { "First" => ids[0] },
        "Names" => dictionary! {
            "Dests" => dictionary! { "Kids" => vec![other.into(), far.into()] },
        },
    });
    let info = Open::new(&bytes).info();
    assert_eq!(info["pageCount"], 2);
    assert_eq!(info["isOutlineTruncated"], false);
    assert_eq!(
        info["outline"],
        serde_json::json!([
            { "title": "一 a", "level": 0, "pageIndex": 0, "isOpen": true },
            { "title": "1.1", "level": 1, "pageIndex": 1, "top": 50.0, "isOpen": false },
            { "title": "elsewhere", "level": 0, "isOpen": false },
            { "title": "unknown", "level": 0, "isOpen": false },
        ])
    );
}

#[test]
fn long_and_deep_outlines_are_cut() {
    let mut paper = Paper::new();
    paper.page(b"");
    let ids: Vec<ObjectId> = (0..60).map(|_| paper.document.new_object_id()).collect();
    for (index, id) in ids.iter().enumerate() {
        let mut item = dictionary! { "Title" => Object::string_literal("t".repeat(1_000)) };
        if let Some(next) = ids.get(index + 1) {
            item.set("First", *next);
        }
        paper.document.objects.insert(*id, Object::Dictionary(item));
    }
    let bytes = paper.save_with(dictionary! { "Outlines" => dictionary! { "First" => ids[0] } });
    let info = Open::new(&bytes).info();
    let outline = info["outline"].as_array().expect("outline");
    assert_eq!(outline.len(), 16);
    assert_eq!(outline[0]["title"].as_str().map(str::len), Some(200));
    assert_eq!(info["isOutlineTruncated"], true);
}

#[test]
fn closed_documents_and_large_requests_have_no_pages() {
    let mut paper = Paper::new();
    paper.page(b"BT /F1 10 Tf 10 700 Td (first) Tj ET");
    let open = Open::new(&paper.save());
    assert!(matches!(
        pdf_document_pages(open.0, 0, 9, None),
        Err(ReaderPreviewError::LimitExceeded)
    ));
    assert!(matches!(
        pdf_document_pages(open.0, 0, 0, None),
        Err(ReaderPreviewError::LimitExceeded)
    ));
    assert!(matches!(
        pdf_document_pages(open.0, 0, 1, Some(cancelled)),
        Err(ReaderPreviewError::Cancelled)
    ));
    assert_eq!(open.pages(1, 4), serde_json::json!([]));
    assert_eq!(open.pages(u32::MAX, 4), serde_json::json!([]));
    let id = open.0;
    drop(open);
    assert!(pdf_document_pages(id, 0, 1, None).is_err());
    assert!(pdf_document_info(id).is_err());
    close_pdf_document(id);
}
