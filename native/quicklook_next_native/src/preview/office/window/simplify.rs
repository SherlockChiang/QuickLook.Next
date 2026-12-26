//! Degrade only a page that exceeds the entire response budget by itself.
use super::super::super::types::{
    OfficeBlockDto, OfficeLayerDto, OfficeLayoutItemDto, OfficePageDto, OfficeParagraphDto,
    OfficeRunDto,
};

const SUMMARY_BYTES: usize = 4096;

pub(super) fn remove_decoration(page: &mut OfficePageDto, layers: &mut [OfficeLayerDto]) {
    page.simplified = true;
    page.layer = None;
    for layer in layers {
        layer.items.clear();
    }
    page.background_gradient = None;
    page.items.retain_mut(|item| {
        item.path = None;
        item.gradient = None;
        item.image_ref.is_some() || item.text.is_some() || !item.blocks.is_empty()
    });
}

/// Keep identity, dimensions and a plain excerpt even if one text box exceeds the budget.
pub(super) fn summarize(page: &mut OfficePageDto) {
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
