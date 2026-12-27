//! Preserve the fill behind a separate text frame when its outline is too expensive.

use super::{OfficeLayerDto, OfficeLayoutItemDto, OfficePageDto};

/// The indices match retain_page_items before any deletions. Only oversized pages pay for
/// this search, bounded by the page's drawing limit. The master is below all slide items.
pub(super) fn find(page: &OfficePageDto, layers: &[OfficeLayerDto]) -> Vec<bool> {
    let mut items: Vec<_> = layers
        .iter()
        .flat_map(|layer| &layer.items)
        .chain(&page.items)
        .enumerate()
        .collect();
    let master_count = items.len() - page.items.len();
    // Match OfficePageRenderer's stable drawing order, including ties.
    items[..master_count].sort_by_key(|(_, item)| item.z_index);
    items[master_count..].sort_by_key(|(_, item)| (!item.behind_text, item.z_index));

    let mut keep = vec![false; items.len()];
    let mut fills: Vec<(usize, &OfficeLayoutItemDto)> = Vec::new();
    for (index, item) in items {
        if item.width <= 0.0 || item.height <= 0.0 {
            continue;
        }
        if item.fill_color.is_some() || item.gradient.is_some() {
            fills.push((index, item));
        } else if item.text.is_some() || !item.blocks.is_empty() {
            if let Some(&(below, _)) = fills.iter().rev().find(|(_, fill)| covers(fill, item)) {
                keep[below] = true;
            }
        }
    }
    keep
}

/// Ignore decorations that only clip the edge of the text box.
fn covers(fill: &OfficeLayoutItemDto, text: &OfficeLayoutItemDto) -> bool {
    let width = (fill.x + fill.width).min(text.x + text.width) - fill.x.max(text.x);
    let height = (fill.y + fill.height).min(text.y + text.height) - fill.y.max(text.y);
    width > 0.0 && height > 0.0 && width * height >= text.width * text.height * 0.5
}

#[cfg(test)]
mod tests {
    use super::{find, OfficeLayoutItemDto, OfficePageDto};

    #[test]
    fn nearest_fill_in_drawing_order_wins_over_edge_and_foreground_artwork() {
        let fill = |x, z_index| OfficeLayoutItemDto {
            x,
            width: 100.0,
            height: 50.0,
            z_index,
            fill_color: Some("#101820".into()),
            ..Default::default()
        };
        let text = OfficeLayoutItemDto {
            text: Some("Heading".into()),
            fill_color: None,
            ..fill(0.0, 3)
        };
        let page = OfficePageDto {
            items: vec![
                fill(0.0, 4),
                text,
                fill(95.0, 2),
                fill(0.0, 1),
                fill(0.0, 0),
            ],
            ..Default::default()
        };
        assert_eq!(find(&page, &[]), [false, false, false, true, false]);
    }
}
