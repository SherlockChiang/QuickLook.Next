//! The pages one response carries. A document is laid out again for every window, so neither the
//! host nor the App ever has to hold all of its pages.
use std::collections::BTreeSet;

use super::super::types::{OfficeBlockDto, OfficeLayerDto, OfficeLayoutItemDto, OfficePageDto};
use super::super::MAX_OFFICE_LAYOUT_IMAGES;
use super::package::{budgeted_json_length, MAX_OFFICE_LAYOUT_JSON_BYTES};

mod simplify;

#[cfg(test)]
mod tests;

/// Pages of a document that can be reached at all.
pub(super) const MAX_OFFICE_PAGES: usize = 10_000;
/// Pages one response may be asked for.
const MAX_WINDOW_PAGES: usize = 32;
/// Pages the first response brings, before anybody scrolled.
const FIRST_WINDOW_PAGES: usize = 16;
/// Pages of a preview that has no way to ask for more.
const ONLY_WINDOW_PAGES: usize = 100;
/// Pages laid out for the first response. Longer documents show sooner with an estimated page
/// count, and the next response brings the exact one.
const FIRST_LAYOUT_PAGES: usize = 256;

/// A range of pages, counted from zero.
#[derive(Clone, Copy, Debug, PartialEq)]
pub(in crate::preview) struct PageWindow {
    first: usize,
    count: usize,
    layout_limit: usize,
}

impl PageWindow {
    /// The first pages, with more to follow on request.
    pub(in crate::preview) const FIRST: Self = Self {
        first: 0,
        count: FIRST_WINDOW_PAGES,
        layout_limit: FIRST_LAYOUT_PAGES,
    };
    /// The first pages of a preview that nothing can follow.
    pub(in crate::preview) const ONLY: Self = Self {
        first: 0,
        count: ONLY_WINDOW_PAGES,
        layout_limit: MAX_OFFICE_PAGES,
    };

    /// A window from the App's page number, which starts at one.
    pub(in crate::preview) fn new(first_page: u32, page_count: u32) -> Option<Self> {
        let first = (first_page as usize).checked_sub(1)?;
        let count = page_count as usize;
        (first < MAX_OFFICE_PAGES && (1..=MAX_WINDOW_PAGES).contains(&count)).then_some(Self {
            first,
            count,
            layout_limit: MAX_OFFICE_PAGES,
        })
    }

    pub(super) fn first(self) -> usize {
        self.first
    }

    pub(super) fn count(self) -> usize {
        self.count
    }

    /// Pages to lay out before the rest of the document is only estimated.
    pub(super) fn layout_limit(self) -> usize {
        self.layout_limit
    }

    /// The page after the window.
    pub(super) fn end(self) -> usize {
        self.first + self.count
    }

    /// Pages of `count` that the App can show, when this response brought `sent` of them.
    pub(super) fn reachable(self, count: usize, sent: usize) -> usize {
        if self == Self::ONLY {
            sent
        } else {
            count
        }
    }

    /// The most pages that could be shown of any document.
    pub(super) fn page_limit(self) -> usize {
        if self == Self::ONLY {
            ONLY_WINDOW_PAGES
        } else {
            MAX_OFFICE_PAGES
        }
    }

    pub(super) fn contains(self, index: usize) -> bool {
        (self.first..self.end()).contains(&index)
    }
}

/// What is left of one response while its pages are added.
#[derive(Default)]
pub(super) struct ResponseBudget {
    json_bytes: usize,
    pictures: BTreeSet<String>,
    has_pages: bool,
}

impl ResponseBudget {
    /// Adds a finished page and the layers it brought along. False ends the response before the
    /// page, and the App asks for it again. Only simplify a page if it cannot fit on its own.
    pub(super) fn admit(
        &mut self,
        page: &mut OfficePageDto,
        layers: &mut [OfficeLayerDto],
    ) -> bool {
        let mut pictures = self.pictures.clone();
        retain_page_items(page, layers, &mut |item, _| {
            pictures.extend(item.image_ref.clone());
            true
        });
        // Reserve the envelope, separators and at most 1,000 runs of page sizes.
        let used = if self.has_pages {
            self.json_bytes
        } else {
            96 * 1024
        };
        let cost = |page: &OfficePageDto, layers: &[OfficeLayerDto]| {
            used + budgeted_json_length(page)
                + layers.iter().map(budgeted_json_length).sum::<usize>()
        };
        let mut json_bytes = cost(page, layers);
        let is_over =
            json_bytes > MAX_OFFICE_LAYOUT_JSON_BYTES || pictures.len() > MAX_OFFICE_LAYOUT_IMAGES;
        if is_over && self.has_pages {
            return false;
        }
        if pictures.len() > MAX_OFFICE_LAYOUT_IMAGES {
            page.simplified = true;
            pictures.clear();
            retain_page_items(page, layers, &mut |item, _| {
                item.image_ref.as_ref().is_none_or(|reference| {
                    pictures.contains(reference)
                        || (pictures.len() < MAX_OFFICE_LAYOUT_IMAGES
                            && pictures.insert(reference.clone()))
                })
            });
            json_bytes = cost(page, layers);
        }
        if json_bytes > MAX_OFFICE_LAYOUT_JSON_BYTES {
            page.simplified = true;
            while json_bytes > MAX_OFFICE_LAYOUT_JSON_BYTES
                && simplify::drop_artwork(page, layers, json_bytes - MAX_OFFICE_LAYOUT_JSON_BYTES)
            {
                json_bytes = cost(page, layers);
            }
            if json_bytes > MAX_OFFICE_LAYOUT_JSON_BYTES {
                simplify::summarize(page, layers);
                json_bytes = cost(page, layers);
            }
        }
        // A later slide may share the original master. Start a fresh response for it.
        self.json_bytes = if page.simplified && !layers.is_empty() {
            MAX_OFFICE_LAYOUT_JSON_BYTES
        } else {
            json_bytes
        };
        self.pictures = pictures;
        self.has_pages = true;
        true
    }
}

/// Only layer and page items share page coordinates. Nested drawings have no page index.
type Keep<'k> = dyn FnMut(&mut OfficeLayoutItemDto, Option<usize>) -> bool + 'k;

fn retain_page_items(page: &mut OfficePageDto, layers: &mut [OfficeLayerDto], keep: &mut Keep<'_>) {
    let mut indices = 0..;
    for layer in layers {
        retain_items(&mut layer.items, &mut indices, keep);
    }
    retain_items(&mut page.items, &mut indices, keep);
    for blocks in [&mut page.header, &mut page.blocks, &mut page.footer] {
        retain_block_items(blocks, keep);
    }
}

fn retain_items(
    items: &mut Vec<OfficeLayoutItemDto>,
    indices: &mut dyn Iterator<Item = usize>,
    keep: &mut Keep<'_>,
) {
    items.retain_mut(|item| {
        retain_block_items(&mut item.blocks, keep);
        keep(item, indices.next())
    });
}

fn retain_block_items(blocks: &mut [OfficeBlockDto], keep: &mut Keep<'_>) {
    for block in blocks {
        if let Some(drawing) = &mut block.drawing {
            retain_items(&mut drawing.items, &mut std::iter::empty(), keep);
        }
        for column in block.columns.iter_mut().flat_map(|set| &mut set.columns) {
            retain_block_items(column, keep);
        }
        for row in block.table.iter_mut().flat_map(|table| &mut table.rows) {
            for cell in &mut row.cells {
                retain_block_items(&mut cell.blocks, keep);
            }
        }
    }
}
