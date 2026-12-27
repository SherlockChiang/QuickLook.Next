//! Documents that stay parsed between the page requests of their preview.
use super::super::super::super::OpenPreview;
use super::super::kept::KeptDocuments;
use super::{
    body, paragraph, prepare, relationships, Entry, OfficeContext, PageWindow, WordDocument,
};

fn document(text: &str) -> WordDocument {
    let entries: [Entry; 1] = [body(&paragraph("", text))];
    prepare(&mut OfficeContext::new(None), &entries).expect("document")
}

fn preview(id: u64) -> OpenPreview {
    OpenPreview {
        id,
        source_len: 100,
        modified_unix: 7,
    }
}

#[test]
fn docx_documents_are_kept_for_their_own_preview_and_file_only() {
    let documents = KeptDocuments::new();
    let (first, second) = (preview(documents.open()), preview(documents.open()));

    assert!(documents.take(first).is_none());
    documents.keep(first, document("First"));
    assert!(documents.take(second).is_none());
    let mut kept = documents.take(first).expect("kept document");
    let layout = kept
        .build_docx_layout(&OfficeContext::new(None), PageWindow::ONLY)
        .expect("layout")
        .expect("pages");
    assert_eq!(layout.total_page_count, 1);
    // Whoever takes it has it alone.
    assert!(documents.take(first).is_none());

    for changed in [
        OpenPreview {
            source_len: 101,
            ..first
        },
        OpenPreview {
            modified_unix: 8,
            ..first
        },
    ] {
        documents.keep(first, document("First"));
        assert!(documents.take(changed).is_none());
        assert!(documents.take(first).is_none());
    }
}

#[test]
fn docx_documents_go_with_their_preview() {
    let documents = KeptDocuments::new();
    documents.keep(preview(0), document("Nobody's"));
    assert!(documents.take(preview(0)).is_none());

    let closed = preview(documents.open());
    documents.keep(closed, document("Closed"));
    documents.close(closed.id);
    assert!(documents.take(closed).is_none());
    // A layout that ends after its preview leaves nothing behind.
    documents.keep(closed, document("Late"));
    assert!(documents.take(closed).is_none());
}

#[test]
fn docx_kept_documents_have_a_limit_in_number_and_size() {
    let documents = KeptDocuments::new();
    let ids = std::iter::repeat_with(|| documents.open())
        .take_while(|id| *id != 0)
        .collect::<Vec<_>>();
    assert_eq!(ids.len(), 4);
    documents.close(ids[0]);
    let id = documents.open();
    assert!(id != 0 && !ids.contains(&id));

    // Four small documents fit, but only three of this size.
    let large = || {
        let entries = [
            relationships(&[("rId1", "styles", "styles.xml")]),
            ("word/styles.xml", "x".repeat(7 << 20)),
            body(&paragraph("", &"x".repeat(15 << 20))),
        ];
        prepare(&mut OfficeContext::new(None), &entries).expect("document")
    };
    let bytes = large().retained_bytes();
    assert!((22 << 20..32 << 20).contains(&bytes), "{bytes} bytes");
    let open = [ids[1], ids[2], ids[3], id].map(preview);
    for preview in open {
        documents.keep(preview, large());
    }
    let kept = open.map(|preview| documents.take(preview).is_some());
    assert_eq!(kept, [true, true, true, false]);
}
