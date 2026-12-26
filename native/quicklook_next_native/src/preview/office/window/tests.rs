use super::super::super::types::{
    OfficeBlockDto, OfficeColumnsDto, OfficeDrawingDto, OfficeLayerDto, OfficeLayoutItemDto,
    OfficePageDto, OfficeTableCellDto, OfficeTableDto, OfficeTableRowDto,
};
use super::{
    PageWindow, ResponseBudget, MAX_OFFICE_LAYOUT_IMAGES, MAX_OFFICE_LAYOUT_JSON_BYTES,
    MAX_OFFICE_PAGES, MAX_WINDOW_PAGES,
};

fn picture(name: usize) -> OfficeLayoutItemDto {
    OfficeLayoutItemDto {
        image_ref: Some(format!("word/media/image{name}.png")),
        ..OfficeLayoutItemDto::default()
    }
}

fn drawing(name: usize) -> OfficeBlockDto {
    OfficeBlockDto {
        drawing: Some(Box::new(OfficeDrawingDto {
            items: vec![picture(name)],
            ..OfficeDrawingDto::default()
        })),
        ..OfficeBlockDto::default()
    }
}

fn page(pictures: impl IntoIterator<Item = usize>) -> OfficePageDto {
    OfficePageDto {
        items: pictures.into_iter().map(picture).collect(),
        ..OfficePageDto::default()
    }
}

#[test]
fn page_windows_accept_only_reachable_pages() {
    let window = PageWindow::new(17, 16).expect("window");
    assert_eq!((window.first(), window.count()), (16, 16));
    assert!(window.contains(16) && window.contains(31));
    assert!(!window.contains(15) && !window.contains(32));

    assert_eq!(PageWindow::new(0, 1), None);
    assert_eq!(PageWindow::new(1, 0), None);
    assert_eq!(PageWindow::new(1, MAX_WINDOW_PAGES as u32 + 1), None);
    assert!(PageWindow::new(MAX_OFFICE_PAGES as u32, 1).is_some());
    assert_eq!(PageWindow::new(MAX_OFFICE_PAGES as u32 + 1, 1), None);
    assert_eq!(PageWindow::new(u32::MAX, u32::MAX), None);
}

#[test]
fn responses_end_before_the_page_with_too_many_pictures() {
    let mut budget = ResponseBudget::default();
    let half = MAX_OFFICE_LAYOUT_IMAGES / 2;

    assert!(budget.admit(&mut page(0..half), &mut []));
    // The same pictures again cost nothing.
    assert!(budget.admit(&mut page(0..half), &mut []));
    let mut layers = [OfficeLayerDto {
        items: vec![picture(half)],
    }];
    assert!(!budget.admit(
        &mut page(half + 1..MAX_OFFICE_LAYOUT_IMAGES + 1),
        &mut layers
    ));
    assert_eq!(layers[0].items.len(), 1, "a refused page stays whole");
    assert!(budget.admit(&mut page(half..MAX_OFFICE_LAYOUT_IMAGES), &mut []));
    assert!(!budget.admit(&mut page([MAX_OFFICE_LAYOUT_IMAGES]), &mut []));
}

#[test]
fn a_first_page_keeps_the_pictures_one_response_can_carry() {
    let table = OfficeBlockDto {
        table: Some(Box::new(OfficeTableDto {
            rows: vec![OfficeTableRowDto {
                cells: vec![OfficeTableCellDto {
                    blocks: vec![drawing(1), drawing(1_000)],
                    ..OfficeTableCellDto::default()
                }],
                ..OfficeTableRowDto::default()
            }],
            ..OfficeTableDto::default()
        })),
        ..OfficeBlockDto::default()
    };
    let columns = OfficeBlockDto {
        columns: Some(Box::new(OfficeColumnsDto {
            columns: vec![vec![drawing(2)], vec![drawing(1_001)]],
            ..OfficeColumnsDto::default()
        })),
        ..OfficeBlockDto::default()
    };
    let mut page = page(0..MAX_OFFICE_LAYOUT_IMAGES);
    page.blocks = vec![table, columns];
    page.footer = vec![drawing(1_002)];

    assert!(ResponseBudget::default().admit(&mut page, &mut []));

    let items = |block: &OfficeBlockDto| block.drawing.as_ref().expect("drawing").items.len();
    assert_eq!(page.items.len(), MAX_OFFICE_LAYOUT_IMAGES);
    let cell = &page.blocks[0].table.as_ref().expect("table").rows[0].cells[0];
    assert_eq!(cell.blocks.iter().map(items).collect::<Vec<_>>(), [1, 0]);
    let columns = &page.blocks[1].columns.as_ref().expect("columns").columns;
    assert_eq!((items(&columns[0][0]), items(&columns[1][0])), (1, 0));
    assert_eq!(items(&page.footer[0]), 0);
}

#[test]
fn responses_end_before_their_json_outgrows_the_control_message() {
    let heavy = || OfficePageDto {
        title: "x".repeat(MAX_OFFICE_LAYOUT_JSON_BYTES * 2 / 3),
        ..OfficePageDto::default()
    };
    let mut budget = ResponseBudget::default();

    assert!(budget.admit(&mut heavy(), &mut []));
    assert!(!budget.admit(&mut heavy(), &mut []));
    assert!(budget.admit(&mut OfficePageDto::default(), &mut []));
}
