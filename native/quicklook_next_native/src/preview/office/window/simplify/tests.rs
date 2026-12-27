use super::super::super::super::types::{
    OfficeBlockDto, OfficeGradientDto, OfficeLayerDto, OfficeLayoutItemDto, OfficePageDto,
};
use super::super::super::package::{budgeted_json_length, MAX_OFFICE_LAYOUT_JSON_BYTES};
use super::super::ResponseBudget;

fn backdrop() -> OfficeLayoutItemDto {
    OfficeLayoutItemDto {
        kind: "shape".to_string(),
        width: 960.0,
        height: 540.0,
        shape: Some("rect".to_string()),
        fill_color: Some("#101820".to_string()),
        ..Default::default()
    }
}

fn freeform(path_bytes: usize) -> OfficeLayoutItemDto {
    OfficeLayoutItemDto {
        y: 120.0,
        height: 300.0,
        shape: Some("path".to_string()),
        path: Some("L".repeat(path_bytes)),
        fill_color: Some("#336699".to_string()),
        ..backdrop()
    }
}

fn white_title() -> OfficeLayoutItemDto {
    OfficeLayoutItemDto {
        kind: "text".to_string(),
        width: 960.0,
        height: 80.0,
        text: Some("White title".to_string()),
        blocks: vec![OfficeBlockDto::default()],
        ..Default::default()
    }
}

fn admit(page: &mut OfficePageDto, layers: &mut [OfficeLayerDto]) -> usize {
    let mut budget = ResponseBudget::default();
    assert!(budget.admit(page, layers));
    budgeted_json_length(page) + layers.iter().map(budgeted_json_length).sum::<usize>()
}

#[test]
fn light_text_keeps_its_dark_backdrop_when_artwork_is_dropped() {
    let share = MAX_OFFICE_LAYOUT_JSON_BYTES / 4;
    let mut page = OfficePageDto {
        background_gradient: Some(OfficeGradientDto {
            angle: None,
            stops: Vec::new(),
        }),
        items: vec![backdrop()],
        ..Default::default()
    };
    page.items.extend((0..6).map(|_| freeform(share)));
    page.items.push(white_title());

    assert!(admit(&mut page, &mut []) <= MAX_OFFICE_LAYOUT_JSON_BYTES);

    assert!(page.simplified);
    assert!(page.background_gradient.is_some());
    assert_eq!(page.items[0].fill_color.as_deref(), Some("#101820"));
    assert_eq!(
        page.items.last().unwrap().text.as_deref(),
        Some("White title")
    );
    // Only as much goes as has to, the topmost first.
    assert_eq!(page.items.len(), 2 + 3);
}

#[test]
fn a_separate_title_keeps_its_filled_box_on_the_slide_or_master() {
    for on_master in [false, true] {
        let mut page = OfficePageDto {
            background_color: Some("#FFFFFF".into()),
            items: vec![white_title()],
            ..Default::default()
        };
        let mut layers = vec![];
        let banner = OfficeLayoutItemDto {
            y: 0.0,
            height: 100.0,
            fill_color: Some("#101820".into()),
            ..freeform(MAX_OFFICE_LAYOUT_JSON_BYTES)
        };
        if on_master {
            page.layer = Some(0);
            layers.push(OfficeLayerDto {
                items: vec![banner],
            });
        } else {
            page.items.insert(0, banner);
        }
        assert!(admit(&mut page, &mut layers) <= MAX_OFFICE_LAYOUT_JSON_BYTES);
        assert!(page.simplified);
        let title = page.items.last().unwrap();
        assert_eq!(title.text.as_deref(), Some("White title"));
        let item = layers
            .first()
            .map_or(&page.items[0], |layer| &layer.items[0]);
        assert_eq!(item.fill_color.as_deref(), Some("#101820"));
        assert_eq!(item.height, 100.0);
        assert!(item.path.is_none() && item.shape.is_none());
    }
}

#[test]
fn the_largest_artwork_goes_first() {
    let mut page = OfficePageDto {
        items: vec![
            freeform(1_000),
            freeform(MAX_OFFICE_LAYOUT_JSON_BYTES),
            freeform(2_000),
        ],
        ..Default::default()
    };
    admit(&mut page, &mut []);
    let paths = page
        .items
        .iter()
        .map(|item| item.path.as_ref().unwrap().len())
        .collect::<Vec<_>>();
    assert_eq!(paths, [1_000, 2_000]);
}

#[test]
fn a_shape_with_text_falls_back_to_its_filled_box() {
    let mut page = OfficePageDto {
        items: vec![OfficeLayoutItemDto {
            text: Some("Inside".to_string()),
            ..freeform(MAX_OFFICE_LAYOUT_JSON_BYTES)
        }],
        ..Default::default()
    };
    admit(&mut page, &mut []);
    let item = &page.items[0];
    assert_eq!(item.text.as_deref(), Some("Inside"));
    assert_eq!(item.fill_color.as_deref(), Some("#336699"));
    assert!(item.path.is_none() && item.shape.is_none());
}

#[test]
fn a_master_keeps_its_backdrop_without_its_heavy_artwork() {
    let mut page = OfficePageDto {
        layer: Some(0),
        items: vec![white_title()],
        ..Default::default()
    };
    let mut layers = [OfficeLayerDto {
        items: vec![backdrop(), freeform(MAX_OFFICE_LAYOUT_JSON_BYTES)],
    }];
    assert!(admit(&mut page, &mut layers) <= MAX_OFFICE_LAYOUT_JSON_BYTES);
    assert!(page.simplified);
    assert_eq!(page.layer, Some(0));
    assert_eq!(layers[0].items.len(), 1);
    assert_eq!(layers[0].items[0].fill_color.as_deref(), Some("#101820"));
}
