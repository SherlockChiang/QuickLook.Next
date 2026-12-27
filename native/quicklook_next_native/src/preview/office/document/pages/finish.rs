//! The last step of a page: its header and footer, and the order of everything on it.
use super::super::super::super::types::OfficePageDto;
use super::super::super::super::OfficeResult;
use super::super::super::drawing_text::format_number;
use super::super::super::geometry::round;
use super::super::flow::Scope;
use super::super::measure::blocks_height;
use super::super::numbering::Counts;
use super::{Document, PageDraft};

impl Document<'_, '_> {
    pub(super) fn finish_page(
        &self,
        draft: PageDraft,
        index: usize,
        page_count: Option<usize>,
    ) -> OfficeResult<OfficePageDto> {
        let section = &self.sections[draft.section];
        let number = draft.number;
        let kind = if section.title_page && draft.opens_section {
            1
        } else if self.different_even_pages && number.is_multiple_of(2) {
            2
        } else {
            0
        };
        let label = format_number(number, &section.number_format);
        let geometry = section.geometry.on_side(draft.geometry.left_hand);
        self.converter.grid.set(None);
        // Headers and footers count for themselves, whichever page was laid out last.
        self.converter.numbering.set_counts(Counts::default());
        self.converter.package.start_page();
        let story = |part: &Option<String>, origin: f64| -> OfficeResult<_> {
            let tree = part
                .as_deref()
                .and_then(|part| Some((part, self.converter.parts.get(part)?)));
            let Some((part, tree)) = tree else {
                return Ok((Vec::new(), Vec::new()));
            };
            let mut scope = Scope::new(part, geometry);
            scope.origin = Some(origin);
            scope.page_number = Some(&label);
            scope.page_count = page_count;
            self.converter.container(tree.root(), &scope)
        };
        let (header, mut items) = story(&section.headers[kind], geometry.header_distance)?;
        let footer_origin = geometry.height - geometry.footer_distance - 20.0;
        let (footer, footer_items) = story(&section.footers[kind], footer_origin)?;
        items.extend(footer_items);
        for item in &mut items {
            item.behind_text = true;
        }

        let width = geometry.text_width();
        let mut margins = draft.geometry.margins;
        if !header.is_empty() {
            let bottom = geometry.header_distance + blocks_height(&header, width);
            margins[1] = margins[1].max(bottom.min(geometry.height * 0.5));
        }
        if !footer.is_empty() {
            let top = geometry.footer_distance + blocks_height(&footer, width);
            margins[3] = margins[3].max(top.min(geometry.height * 0.4));
        }
        let mut floating = draft.items;
        floating.sort_by(|left, right| left.0.total_cmp(&right.0));
        items.extend(floating.into_iter().flat_map(|(_, items)| items));
        items.sort_by_key(|item| !item.behind_text);
        for (index, item) in items.iter_mut().enumerate() {
            item.z_index = index;
        }
        let has_stories = !header.is_empty() || !footer.is_empty();
        Ok(OfficePageDto {
            title: format!("Page {index}"),
            index,
            width: round(geometry.width),
            height: round(geometry.height),
            background_color: Some(
                self.background
                    .clone()
                    .unwrap_or_else(|| "#FFFFFF".to_string()),
            ),
            items,
            margins: Some(margins.map(round)),
            blocks: draft.blocks,
            header,
            footer,
            header_footer_distance: has_stories.then_some([
                round(geometry.header_distance),
                round(geometry.footer_distance),
            ]),
            ..OfficePageDto::default()
        })
    }
}
