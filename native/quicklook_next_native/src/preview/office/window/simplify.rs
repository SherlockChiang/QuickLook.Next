//! Degrade only a page that exceeds the entire response budget by itself.

use std::collections::BTreeSet;

use super::super::super::types::{
    OfficeBlockDto, OfficeLayerDto, OfficeLayoutItemDto, OfficePageDto, OfficeParagraphDto,
    OfficeRunDto,
};
use super::super::package::budgeted_json_length;
use super::retain_page_items;

mod backdrops;

#[cfg(test)]
mod tests;

const SUMMARY_BYTES: usize = 4096;

/// Drops artwork worth `excess` bytes, the largest first. What is cheap stays, above all the backdrop
/// that makes light text readable. False when there is nothing left to drop.
pub(super) fn drop_artwork(
    page: &mut OfficePageDto,
    layers: &mut [OfficeLayerDto],
    excess: usize,
) -> bool {
    let backdrops = backdrops::find(page, layers);
    let keep_box = |item: &OfficeLayoutItemDto, index: Option<usize>| {
        has_content(item) || index.is_some_and(|i| backdrops[i])
    };
    let mut costs = Vec::new();
    retain_page_items(page, layers, &mut |item, index| {
        let cost = if keep_box(item, index) {
            item.path.as_ref().map_or(0, String::len)
        } else {
            budgeted_json_length(item)
        };
        costs.push((cost, costs.len()));
        true
    });
    costs.sort_unstable_by(|left, right| right.cmp(left));
    let mut saved = 0;
    let dropped = costs
        .into_iter()
        .take_while(|(cost, _)| {
            let wanted = *cost > 0 && saved < excess;
            saved += cost;
            wanted
        })
        .map(|(_, position)| position)
        .collect::<BTreeSet<_>>();
    let mut position = 0;
    retain_page_items(page, layers, &mut |item, index| {
        position += 1;
        if !dropped.contains(&(position - 1)) {
            return true;
        }
        // The plain box keeps the fill behind its own text or a separate text frame.
        item.path = None;
        item.shape = None;
        keep_box(item, index)
    });
    !dropped.is_empty()
}

fn has_content(item: &OfficeLayoutItemDto) -> bool {
    item.image_ref.is_some() || item.text.is_some() || !item.blocks.is_empty()
}

/// Keep identity, dimensions and a plain excerpt even if one text box exceeds the budget.
pub(super) fn summarize(page: &mut OfficePageDto, layers: &mut [OfficeLayerDto]) {
    for layer in layers {
        layer.items.clear();
    }
    let mut excerpt = Excerpt::default();
    excerpt.blocks(&page.blocks);
    excerpt.items(&page.items);
    excerpt.blocks(&page.header);
    excerpt.blocks(&page.footer);
    let mut text = excerpt.0;
    if text.trim().is_empty() {
        text = page.title.chars().take(160).collect();
    }
    *page = OfficePageDto {
        title: page.title.chars().take(160).collect(),
        simplified: true,
        index: page.index,
        width: page.width,
        height: page.height,
        margins: Some([16.0; 4]),
        blocks: vec![OfficeBlockDto {
            paragraph: Some(Box::new(OfficeParagraphDto {
                runs: vec![OfficeRunDto {
                    text,
                    font_size: 16.0,
                    ..OfficeRunDto::default()
                }],
                ..OfficeParagraphDto::default()
            })),
            ..OfficeBlockDto::default()
        }],
        ..OfficePageDto::default()
    };
}

#[derive(Default)]
struct Excerpt(String);

impl Excerpt {
    fn push(&mut self, text: &str) {
        let remaining = SUMMARY_BYTES - self.0.len();
        self.0
            .push_str(&text[..text.floor_char_boundary(remaining)]);
    }

    fn items(&mut self, items: &[OfficeLayoutItemDto]) {
        for item in items {
            if self.0.len() == SUMMARY_BYTES {
                return;
            }
            if item.blocks.is_empty() {
                if let Some(text) = &item.text {
                    self.push(text);
                    self.push("\n");
                }
            } else {
                self.blocks(&item.blocks);
            }
        }
    }

    fn blocks(&mut self, blocks: &[OfficeBlockDto]) {
        for block in blocks {
            if self.0.len() == SUMMARY_BYTES {
                return;
            }
            if let Some(paragraph) = &block.paragraph {
                for run in paragraph
                    .runs
                    .iter()
                    .chain(&paragraph.center_runs)
                    .chain(&paragraph.end_runs)
                {
                    self.push(&run.text);
                }
                self.push("\n");
            }
            if let Some(drawing) = &block.drawing {
                self.items(&drawing.items);
            }
            for column in block.columns.iter().flat_map(|set| &set.columns) {
                self.blocks(column);
            }
            for row in block.table.iter().flat_map(|table| &table.rows) {
                for cell in &row.cells {
                    self.blocks(&cell.blocks);
                }
            }
        }
    }
}
