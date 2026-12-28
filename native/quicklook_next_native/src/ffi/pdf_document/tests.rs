use std::fs::File;
use std::io::Write;
use std::os::windows::io::AsRawHandle;

use super::{
    ql_close_pdf_document, ql_open_pdf_document_handle, ql_pdf_document_info, ql_pdf_document_pages,
};

const PDF: &str = "%PDF-1.4\n\
    1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj\n\
    2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1/MediaBox[0 0 100 100]>>endobj\n\
    3 0 obj<</Type/Page/Parent 2 0 R/Contents 4 0 R/Resources<</Font<</F 5 0 R>>>>>>endobj\n\
    4 0 obj<</Length 34>>stream\nBT /F 10 Tf 10 50 Td (Hello) Tj ET\nendstream endobj\n\
    5 0 obj<</Type/Font/Subtype/Type1/BaseFont/Courier>>endobj\n";

extern "C" fn cancelled() -> bool {
    true
}

/// The document above with its table of objects, in a file that is deleted at the end.
struct Sample(std::path::PathBuf);

impl Sample {
    fn new(name: &str) -> Self {
        let mut bytes = PDF.to_owned();
        let mut table = String::from("xref\n0 6\n0000000000 65535 f \n");
        for id in 1..6 {
            let offset = PDF.find(&format!("{id} 0 obj")).expect("object");
            table.push_str(&format!("{offset:010} 00000 n \n"));
        }
        let start = bytes.len();
        bytes.push_str(&table);
        bytes.push_str(&format!(
            "trailer<</Root 1 0 R/Size 6>>\nstartxref\n{start}\n%%EOF"
        ));
        let path =
            std::env::temp_dir().join(format!("quicklook-next-{name}-{}.pdf", std::process::id()));
        File::create(&path)
            .and_then(|mut file| file.write_all(bytes.as_bytes()))
            .expect("write sample");
        Self(path)
    }

    fn open(&self, name: &str, cancel: Option<crate::CancelCallback>) -> (i32, u64) {
        let file = File::open(&self.0).expect("open sample");
        let length = file.metadata().expect("sample length").len();
        // Other tests share the few places for open documents and give them back.
        for _ in 0..2_000 {
            let mut document = u64::MAX;
            // SAFETY: The file, its name and the output outlive the call.
            let status = unsafe {
                ql_open_pdf_document_handle(
                    file.as_raw_handle() as isize,
                    length,
                    name.as_ptr(),
                    name.len(),
                    &mut document,
                    cancel,
                )
            };
            if status != -9 {
                return (status, document);
            }
            std::thread::sleep(std::time::Duration::from_millis(5));
        }
        panic!("no place for another document");
    }
}

impl Drop for Sample {
    fn drop(&mut self) {
        let _ = std::fs::remove_file(&self.0);
    }
}

fn json(call: impl Fn(*mut u8, usize, *mut usize) -> i32) -> Result<String, i32> {
    let mut required = usize::MAX;
    let status = call(std::ptr::null_mut(), 0, &mut required);
    if status != -2 {
        return Err(status);
    }
    let mut output = vec![0u8; required];
    assert_eq!(call(output.as_mut_ptr(), output.len(), &mut required), 0);
    assert_eq!(required, output.len());
    Ok(String::from_utf8(output).expect("UTF-8"))
}

fn info(document: u64) -> Result<String, i32> {
    // SAFETY: `json` passes a live buffer with its length and a live scalar.
    json(|buffer, length, required| unsafe {
        ql_pdf_document_info(document, buffer, length, required)
    })
}

fn pages(document: u64, first: u32, count: u32) -> Result<String, i32> {
    // SAFETY: `json` passes a live buffer with its length and a live scalar.
    json(|buffer, length, required| unsafe {
        ql_pdf_document_pages(document, first, count, buffer, length, required, None)
    })
}

#[test]
fn a_document_outlives_its_file_handle_until_it_is_closed() {
    let sample = Sample::new("document");
    let (status, document) = sample.open("sample.pdf", None);
    assert_eq!(status, 0);
    assert_ne!(document, 0);
    drop(sample);

    let expected = r#"{"pageCount":1,"outline":[],"isOutlineTruncated":false}"#;
    assert_eq!(info(document).as_deref(), Ok(expected));
    let page = pages(document, 0, 4).expect("pages");
    assert!(page.contains(r#""text":"Hello""#), "{page}");
    assert_eq!(pages(document, 1, 1).as_deref(), Ok("[]"));
    assert_eq!(pages(document, 0, 0), Err(-9));
    assert_eq!(pages(document, 0, u32::MAX), Err(-9));

    ql_close_pdf_document(document);
    ql_close_pdf_document(document);
    ql_close_pdf_document(u64::MAX);
    assert_eq!(info(document), Err(-4));
    assert_eq!(pages(document, 0, 1), Err(-4));
}

#[test]
fn failures_leave_no_document() {
    let sample = Sample::new("failures");
    assert_eq!(sample.open("sample.pdf", Some(cancelled)), (-3, 0));
    assert_eq!(sample.open("", None), (-1, 0));

    let name = b"sample.pdf";
    let mut document = u64::MAX;
    // SAFETY: The name and the output outlive the call, which does not touch the invalid HANDLE.
    let status = unsafe {
        ql_open_pdf_document_handle(-1, 10, name.as_ptr(), name.len(), &mut document, None)
    };
    assert_eq!((status, document), (-6, 0));
    // SAFETY: A null output is refused before anything else happens.
    let status = unsafe {
        ql_open_pdf_document_handle(
            -1,
            10,
            name.as_ptr(),
            name.len(),
            std::ptr::null_mut(),
            None,
        )
    };
    assert_eq!(status, -1);
}

#[test]
fn outputs_are_checked() {
    let mut required = usize::MAX;
    // SAFETY: Null outputs are refused; the scalar outlives the calls.
    unsafe {
        assert_eq!(
            ql_pdf_document_info(0, std::ptr::null_mut(), 0, std::ptr::null_mut()),
            -1
        );
        assert_eq!(
            ql_pdf_document_info(0, std::ptr::null_mut(), 5, &mut required),
            -1
        );
        assert_eq!(required, 0);
        let cancel: Option<crate::CancelCallback> = Some(cancelled);
        assert_eq!(
            ql_pdf_document_pages(0, 0, 1, std::ptr::null_mut(), 0, &mut required, cancel),
            -3
        );
    }
}
