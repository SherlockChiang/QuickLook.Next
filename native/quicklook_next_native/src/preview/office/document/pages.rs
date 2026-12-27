//! Sections, headers and footers, and the placement of converted content on pages.
use super::super::super::types::{
    OfficeBlockDto, OfficeColumnsDto, OfficeDrawingDto, OfficeLayoutItemDto, OfficePageDto,
    OfficePageSizeDto, OfficeTableDto,
};
use super::super::super::OfficeResult;
use super::super::drawing_text::format_number;
use super::super::geometry::round;
use super::super::package::Package;
use super::super::window::{PageWindow, ResponseBudget};
use super::super::xml::XmlNode;
use super::flow::{flow_children, Converter, PageGeometry, Piece, Scope};
use super::measure::{block_height, blocks_height, row_height};
use super::styles::{dips, toggle};

const MAX_COLUMNS: usize = 8;
/// How far estimated text may run over a page before a page Word measured is split anyway.
const TRUSTED_OVERFLOW: f64 = 1.5;
/// Changes of page size the App hears about. Later pages keep the last size until they arrive.
const MAX_PAGE_SIZES: usize = 1_000;

/// Header or footer parts for ordinary, first and even pages.
type Stories = [Option<String>; 3];
const STORY_TYPES: [&str; 3] = ["default", "first", "even"];

pub(super) struct Section {
    geometry: PageGeometry,
    nodes: Vec<u32>,
    continuous: bool,
    columns: usize,
    gap: f64,
    title_page: bool,
    headers: Stories,
    footers: Stories,
    grid: Option<f64>,
    number_start: Option<u32>,
    number_format: String,
}

/// Splits the body into its sections. A section's properties stand at its end.
pub(super) fn sections<'a>(
    body: XmlNode<'a>,
    part: &str,
    package: &Package,
    mirrored: bool,
) -> Vec<Section> {
    let mut sections: Vec<Section> = Vec::new();
    let mut nodes = Vec::new();
    let mut last = None;
    for node in flow_children(body) {
        if node.is("sectPr") {
            last = Some(node);
            continue;
        }
        nodes.push(node.index());
        if let Some(properties) = node.path(&["pPr", "sectPr"]) {
            let previous = sections.last();
            let section = Section::parse(
                Some(properties),
                std::mem::take(&mut nodes),
                previous,
                part,
                package,
            );
            sections.push(section);
        }
    }
    if !nodes.is_empty() || sections.is_empty() {
        let section = Section::parse(last, nodes, sections.last(), part, package);
        sections.push(section);
    }
    for section in &mut sections {
        section.geometry.mirrored = mirrored;
    }
    sections
}

impl Section {
    fn parse<'a>(
        node: Option<XmlNode<'a>>,
        nodes: Vec<u32>,
        previous: Option<&Section>,
        part: &str,
        package: &Package,
    ) -> Self {
        let child = |name: &str| node.and_then(|node| node.child(name));
        let size = child("pgSz");
        let margins = child("pgMar");
        let length = |node: Option<XmlNode<'_>>, name: &str, default: f64| {
            node.and_then(|node| dips(node, name)).unwrap_or(default)
        };
        let width = length(size, "w", 816.0).clamp(96.0, 4_000.0);
        let height = length(size, "h", 1_056.0).clamp(96.0, 4_000.0);
        // Negative vertical margins only mean that headers may not push the text.
        let side = |name: &str, limit: f64| length(margins, name, 96.0).abs().min(limit * 0.45);
        let gutter = length(margins, "gutter", 0.0).clamp(0.0, width * 0.2);
        let columns = child("cols");
        let count = columns.and_then(|node| node.number("num")).unwrap_or(1.0);
        let grid = child("docGrid").and_then(|node| {
            let on_lines = matches!(
                node.attr("type").as_deref(),
                Some("lines" | "linesAndChars" | "snapToChars")
            );
            dips(node, "linePitch").filter(|pitch| on_lines && *pitch > 1.0)
        });
        let stories = |element: &str, inherited: Option<&Stories>| -> Stories {
            let mut stories = inherited.cloned().unwrap_or_default();
            for reference in node.into_iter().flat_map(XmlNode::children) {
                if !reference.is(element) {
                    continue;
                }
                let kind = reference.attr("type");
                let index = STORY_TYPES
                    .iter()
                    .position(|name| kind.as_deref() == Some(name))
                    .unwrap_or(0);
                stories[index] = reference
                    .prefixed_attr("id")
                    .and_then(|id| package.target(part, &id))
                    .map(str::to_string);
            }
            stories
        };
        let numbers = child("pgNumType");
        Self {
            geometry: PageGeometry {
                width,
                height,
                margins: [
                    side("left", width) + gutter,
                    side("top", height),
                    side("right", width),
                    side("bottom", height),
                ],
                header_distance: length(margins, "header", 48.0).clamp(0.0, height * 0.4),
                footer_distance: length(margins, "footer", 48.0).clamp(0.0, height * 0.4),
                mirrored: false,
                left_hand: false,
            },
            nodes,
            continuous: child("type")
                .and_then(|node| node.attr("val"))
                .is_some_and(|value| value == "continuous"),
            columns: (count.max(1.0) as usize).min(MAX_COLUMNS),
            gap: columns
                .and_then(|node| dips(node, "space"))
                .unwrap_or(48.0)
                .clamp(0.0, 200.0),
            title_page: node.and_then(|node| toggle(node, "titlePg")) == Some(true),
            headers: stories("headerReference", previous.map(|section| &section.headers)),
            footers: stories("footerReference", previous.map(|section| &section.footers)),
            grid,
            number_start: numbers
                .and_then(|node| node.number("start"))
                .map(|value| value.max(0.0) as u32),
            number_format: numbers
                .and_then(|node| node.attr("fmt"))
                .map_or_else(|| "decimal".to_string(), |value| value.into_owned()),
        }
    }

    fn column_width(&self) -> f64 {
        let count = self.columns as f64;
        ((self.geometry.text_width() - self.gap * (count - 1.0)) / count).max(24.0)
    }
}

struct PageDraft {
    section: usize,
    /// The number Word prints on the page. Even ones are left-hand pages.
    number: u32,
    /// The first page of its section.
    opens_section: bool,
    geometry: PageGeometry,
    blocks: Vec<OfficeBlockDto>,
    keep_next: Vec<bool>,
    /// Floating items with their stacking order.
    items: Vec<(f64, Vec<OfficeLayoutItemDto>)>,
    used: f64,
}

impl PageDraft {
    fn is_empty(&self) -> bool {
        self.blocks.is_empty() && self.items.is_empty()
    }
}

pub(super) struct Document<'c, 'a> {
    pub(super) converter: &'c Converter<'a>,
    pub(super) sections: &'c [Section],
    pub(super) part: &'c str,
    /// Word stored where it broke the pages itself.
    pub(super) has_rendered_breaks: bool,
    pub(super) different_even_pages: bool,
    pub(super) background: Option<String>,
}

pub(super) struct Pages {
    /// The pages of the window, or fewer when they are too much for one response.
    pub(super) pages: Vec<OfficePageDto>,
    /// Pages of the whole document, as far as it could be laid out.
    pub(super) count: usize,
    /// The share of the document those pages hold.
    pub(super) share: f64,
    pub(super) sizes: Vec<OfficePageSizeDto>,
}

/// Floating items on their way to a page.
struct PageItems {
    order: f64,
    items: Vec<OfficeLayoutItemDto>,
    mirror: f64,
}

struct Paginator<'c, 'a> {
    document: &'c Document<'c, 'a>,
    window: PageWindow,
    /// The page that still takes content.
    current: Option<PageDraft>,
    /// Pages before the current one. Only those inside the window are kept.
    closed: usize,
    kept: Vec<PageDraft>,
    /// How many of the last closed pages have nothing on them.
    empty_tail: usize,
    last_number: Option<u32>,
    sizes: Vec<OfficePageSizeDto>,
    pending: Vec<PageItems>,
    /// Content of a section with several columns, up to the next page break.
    columns: Vec<(OfficeBlockDto, bool)>,
    section: usize,
}

impl Paginator<'_, '_> {
    fn section(&self) -> &Section {
        &self.document.sections[self.section]
    }

    fn is_full(&self) -> bool {
        self.closed >= self.window.layout_limit()
    }

    fn start_page(&mut self, opens_section: bool) {
        self.close_page();
        self.document.converter.package.start_page();
        let section = self.section();
        let number = match section.number_start.filter(|_| opens_section) {
            Some(start) => start,
            None => self
                .last_number
                .map_or(1, |number| number.saturating_add(1)),
        };
        let geometry = section.geometry.on_side(number.is_multiple_of(2));
        self.current = Some(PageDraft {
            section: self.section,
            number,
            opens_section,
            geometry,
            blocks: Vec::new(),
            keep_next: Vec::new(),
            items: Vec::new(),
            used: 0.0,
        });
    }

    fn close_page(&mut self) {
        let Some(page) = self.current.take() else {
            return;
        };
        self.empty_tail = if page.is_empty() {
            self.empty_tail + 1
        } else {
            0
        };
        self.last_number = Some(page.number);
        let (width, height) = (round(page.geometry.width), round(page.geometry.height));
        let has_room = self.sizes.len() < MAX_PAGE_SIZES;
        match self.sizes.last_mut() {
            Some(size) if size.width == width && size.height == height => size.count += 1,
            _ if has_room => self.sizes.push(OfficePageSizeDto {
                count: 1,
                width,
                height,
            }),
            _ => {}
        }
        if self.window.contains(self.closed) {
            self.kept.push(page);
        }
        self.closed += 1;
    }

    fn page(&mut self) -> &mut PageDraft {
        if self.current.is_none() {
            self.start_page(true);
        }
        self.current.as_mut().expect("a page was just started")
    }

    fn is_page_empty(&self) -> bool {
        self.current.as_ref().is_none_or(PageDraft::is_empty) && self.pending.is_empty()
    }

    /// Room for text on a page, stretched where Word already decided about the breaks.
    fn limit(&mut self) -> f64 {
        let factor = if self.document.has_rendered_breaks {
            TRUSTED_OVERFLOW
        } else {
            1.0
        };
        self.page().geometry.text_height() * factor
    }

    /// Continues on a new page and takes headings that belong to the next text along.
    fn overflow(&mut self) {
        let mut moved = Vec::new();
        let page = self.page();
        while moved.len() < 4 && page.blocks.len() > 1 && page.keep_next.last() == Some(&true) {
            page.keep_next.pop();
            moved.extend(page.blocks.pop());
        }
        self.start_page(false);
        for block in moved.into_iter().rev() {
            self.append(block, true);
        }
    }

    fn append(&mut self, mut block: OfficeBlockDto, keep_next: bool) {
        let width = self.page().geometry.text_width();
        self.settle_pending();
        let page = self.page();
        if page.blocks.is_empty() && page.used == 0.0 && !page.opens_section {
            // Word drops the space above the first paragraph of a page it broke itself.
            if let Some(paragraph) = &mut block.paragraph {
                paragraph.space_before = 0.0;
            }
        }
        page.used += block_height(&block, width);
        page.blocks.push(block);
        page.keep_next.push(keep_next);
    }

    fn place(&mut self, piece: Piece) {
        match piece {
            Piece::Block { block, keep_next } => {
                if self.section().columns > 1 {
                    self.columns.push((block, false));
                    return;
                }
                let limit = self.limit();
                let page = self.page();
                let height = block_height(&block, page.geometry.text_width());
                // The space below the last paragraph may hang over the edge.
                let trailing = block
                    .paragraph
                    .as_ref()
                    .map_or(0.0, |paragraph| paragraph.space_after);
                if page.used + height - trailing > limit + 1.0 && !page.blocks.is_empty() {
                    self.overflow();
                }
                self.append(block, keep_next);
            }
            Piece::Table {
                table,
                breaks,
                header_rows,
            } => {
                if self.section().columns > 1 {
                    self.columns.push((table_block(table), false));
                } else {
                    self.place_table(table, &breaks, header_rows);
                }
            }
            Piece::PageBreak { soft } => {
                self.flush_columns(false);
                if soft && self.is_page_empty() {
                    return;
                }
                self.settle_pending();
                self.page();
                self.start_page(false);
            }
            Piece::ColumnBreak => {
                if self.section().columns > 1 {
                    self.columns.push((OfficeBlockDto::default(), true));
                } else if !self.is_page_empty() {
                    self.start_page(false);
                }
            }
            Piece::PageItems {
                order,
                items,
                mirror,
            } => self.pending.push(PageItems {
                order,
                items,
                mirror,
            }),
            Piece::Narrow {
                left,
                right,
                mirrored,
            } => {
                let page = self.page();
                let (left, right) = if mirrored && page.geometry.left_hand {
                    (right, left)
                } else {
                    (left, right)
                };
                let limit = page.geometry.width * 0.7;
                let margins = &mut page.geometry.margins;
                let left = left.max(0.0);
                let right = right.max(0.0);
                if margins[0] + margins[2] + left + right < limit {
                    margins[0] += left;
                    margins[2] += right;
                }
            }
            Piece::StartBelow(y) => {
                self.flush_columns(false);
                let page = self.page();
                let gap = y - page.geometry.margins[1] - page.used;
                if gap > 0.0 && page.used + gap < page.geometry.text_height() * 0.9 {
                    self.append(spacer(gap), true);
                }
            }
        }
    }

    fn place_table(&mut self, table: OfficeTableDto, breaks: &[bool], header_rows: usize) {
        let heights = table
            .rows
            .iter()
            .map(|row| row_height(&table, row))
            .collect::<Vec<_>>();
        let header = table.rows[..header_rows].to_vec();
        let header_height: f64 = heights[..header_rows].iter().sum();
        let OfficeTableDto {
            column_widths,
            rows,
            alignment,
            indent,
        } = table;
        let empty = || OfficeTableDto {
            column_widths: column_widths.clone(),
            rows: Vec::new(),
            alignment,
            indent,
        };
        let mut part = empty();
        let mut part_height = 0.0;
        for (index, row) in rows.into_iter().enumerate() {
            let limit = self.limit();
            let used = self.page().used;
            let has_content = index >= header_rows && (!part.rows.is_empty() || used > 0.0);
            let breaks_here = breaks.get(index) == Some(&true) && index > 0;
            let overflows = used + part_height + heights[index] > limit + 1.0;
            if has_content && (breaks_here || overflows) {
                if !part.rows.is_empty() {
                    clamp_row_spans(&mut part);
                    self.append(table_block(std::mem::replace(&mut part, empty())), false);
                }
                self.overflow();
                if self.is_full() {
                    return;
                }
                part_height = 0.0;
                if index >= header_rows && header_rows > 0 {
                    part.rows.extend(header.iter().cloned());
                    part_height = header_height;
                }
            }
            part_height += heights[index];
            part.rows.push(row);
        }
        if !part.rows.is_empty() {
            clamp_row_spans(&mut part);
            self.append(table_block(part), false);
        }
    }

    /// Puts the floating items collected so far on the current page.
    fn settle_pending(&mut self) {
        if self.pending.is_empty() {
            return;
        }
        let pending = std::mem::take(&mut self.pending);
        let page = self.page();
        for mut floating in pending {
            if page.geometry.left_hand {
                for item in &mut floating.items {
                    item.x = round(item.x + floating.mirror);
                }
            }
            page.items.push((floating.order, floating.items));
        }
    }

    /// Distributes collected blocks over the section's columns.
    fn flush_columns(&mut self, balance: bool) {
        if self.columns.is_empty() {
            return;
        }
        let count = self.section().columns;
        let gap = self.section().gap;
        let width = self.section().column_width();
        let blocks = std::mem::take(&mut self.columns);
        let has_breaks = blocks.iter().any(|(_, breaks)| *breaks);
        let total: f64 = blocks
            .iter()
            .map(|(block, _)| block_height(block, width))
            .sum();
        let mut room = self.limit() - self.page().used;
        if room < 40.0 && self.page().used > 0.0 {
            self.start_page(false);
            room = self.limit();
        }
        let target_for = |room: f64| {
            if balance && !has_breaks {
                (total / count as f64).min(room)
            } else {
                room
            }
        };
        let mut target = target_for(room);
        let mut columns: Vec<Vec<OfficeBlockDto>> = vec![Vec::new()];
        let mut used = 0.0;
        for (block, breaks) in blocks {
            let height = block_height(&block, width);
            // A block that is mostly past the target starts the next column.
            let is_full = used > 0.0 && used + height * 0.5 > target;
            if breaks || is_full {
                if columns.len() < count {
                    columns.push(Vec::new());
                } else if breaks || used + height > room {
                    self.append(
                        columns_block(gap, count, std::mem::take(&mut columns)),
                        false,
                    );
                    self.start_page(false);
                    if self.is_full() {
                        return;
                    }
                    room = self.limit();
                    target = target_for(room);
                    columns.push(Vec::new());
                }
                if breaks || is_full {
                    used = 0.0;
                }
            }
            if !breaks {
                used += height;
                if let Some(column) = columns.last_mut() {
                    column.push(block);
                }
            }
        }
        self.append(columns_block(gap, count, columns), false);
    }
}

fn columns_block(gap: f64, count: usize, mut columns: Vec<Vec<OfficeBlockDto>>) -> OfficeBlockDto {
    columns.resize(count, Vec::new());
    OfficeBlockDto {
        columns: Some(Box::new(OfficeColumnsDto {
            gap: round(gap),
            columns,
        })),
        ..OfficeBlockDto::default()
    }
}

fn table_block(table: OfficeTableDto) -> OfficeBlockDto {
    OfficeBlockDto {
        table: Some(Box::new(table)),
        ..OfficeBlockDto::default()
    }
}

fn spacer(height: f64) -> OfficeBlockDto {
    OfficeBlockDto {
        drawing: Some(Box::new(OfficeDrawingDto {
            height: round(height),
            ..OfficeDrawingDto::default()
        })),
        ..OfficeBlockDto::default()
    }
}

/// Ends vertical merges at the last row of a table part.
fn clamp_row_spans(table: &mut OfficeTableDto) {
    let count = table.rows.len();
    for (index, row) in table.rows.iter_mut().enumerate() {
        for cell in &mut row.cells {
            cell.row_span = cell.row_span.clamp(1, count - index);
        }
    }
}

impl Document<'_, '_> {
    /// Lays out the document from its start, so that every page is where any other window has it,
    /// and keeps the pages of this window.
    pub(super) fn build(&self, window: PageWindow) -> OfficeResult<Pages> {
        let mut paginator = Paginator {
            document: self,
            window,
            current: None,
            closed: 0,
            kept: Vec::new(),
            empty_tail: 0,
            last_number: None,
            sizes: Vec::new(),
            pending: Vec::new(),
            columns: Vec::new(),
            section: 0,
        };
        let total_nodes: usize = self
            .sections
            .iter()
            .map(|section| section.nodes.len())
            .sum();
        let tree = &self.converter.parts[self.part];
        let mut done_nodes = 0;
        let mut pieces = Vec::new();
        'sections: for (index, section) in self.sections.iter().enumerate() {
            paginator.section = index;
            self.converter.grid.set(section.grid);
            let same_size = index > 0
                && self.sections[index - 1].geometry.width == section.geometry.width
                && self.sections[index - 1].geometry.height == section.geometry.height;
            if index == 0 || !(section.continuous && same_size) {
                paginator.settle_pending();
                if index > 0 && paginator.is_page_empty() {
                    paginator.current = None;
                }
                paginator.start_page(true);
            }
            let mut scope = Scope::new(self.part, section.geometry);
            scope.width = section.column_width();
            for (position, node) in section.nodes.iter().enumerate() {
                if paginator.is_full() {
                    break 'sections;
                }
                let neighbours = [
                    position
                        .checked_sub(1)
                        .map(|index| tree.node(section.nodes[index])),
                    section.nodes.get(position + 1).map(|i| tree.node(*i)),
                ];
                self.converter
                    .block(tree.node(*node), neighbours, &scope, &mut pieces)?;
                for piece in pieces.drain(..) {
                    paginator.place(piece);
                    if paginator.is_full() {
                        break;
                    }
                }
                done_nodes += 1;
            }
            let balance = self
                .sections
                .get(index + 1)
                .is_some_and(|next| next.continuous);
            paginator.flush_columns(balance);
        }
        paginator.settle_pending();
        let is_cut = paginator.is_full();
        if !is_cut {
            paginator.close_page();
        }
        // A trailing page break leaves nothing worth showing.
        let trailing = if is_cut { 0 } else { paginator.empty_tail };
        let count = (paginator.closed - trailing).max(1);
        let mut drafts = paginator.kept;
        drafts.truncate(count.saturating_sub(window.first()));

        let page_count = (!is_cut).then_some(count);
        let mut budget = ResponseBudget::default();
        let mut pages = Vec::new();
        for (index, draft) in drafts.into_iter().enumerate() {
            let mut page = self.finish_page(draft, window.first() + index + 1, page_count)?;
            if !budget.admit(&mut page, &mut []) {
                break;
            }
            pages.push(page);
        }
        let share = done_nodes as f64 / total_nodes.max(1) as f64;
        Ok(Pages {
            pages,
            count,
            share: if is_cut { share.min(0.99) } else { 1.0 },
            sizes: paginator.sizes,
        })
    }

    fn finish_page(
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
