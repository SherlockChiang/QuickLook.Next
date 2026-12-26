//! Turns Word paragraphs, tables and drawings into pieces that can be placed on pages.
mod floating;
mod tables;

use std::cell::Cell;
use std::collections::BTreeMap;

use super::super::super::types::{
    OfficeBlockDto, OfficeLayoutItemDto, OfficeParagraphDto, OfficeRunDto, OfficeTableDto,
};
use super::super::super::{OfficeContext, OfficeResult};
use super::super::drawing_text::{
    math_text, push_run, symbol_text, text_width, CharacterStyle, DIPS_PER_POINT,
};
use super::super::geometry::round;
use super::super::package::{alternate_content, Package};
use super::super::theme::Color;
use super::super::xml::{XmlNode, XmlTree};
use super::measure::{natural_line_height, runs_width};
use super::numbering::{Numbering, Suffix};
use super::styles::{
    leader_character, LineSpacing, ParagraphProps, Styles, TabAlignment, TablePart, WordTheme,
};
use floating::Picture;

const MAX_NESTING: usize = 4;
const MAX_PARAGRAPH_CHARS: usize = 50_000;

/// The size of a page and its text area.
#[derive(Clone, Copy, Debug, PartialEq)]
pub(super) struct PageGeometry {
    pub(super) width: f64,
    pub(super) height: f64,
    /// Left, top, right, bottom.
    pub(super) margins: [f64; 4],
    pub(super) header_distance: f64,
    pub(super) footer_distance: f64,
    /// Left-hand pages have their side margins the other way round.
    pub(super) mirrored: bool,
    pub(super) left_hand: bool,
}

impl PageGeometry {
    pub(super) fn on_side(mut self, left_hand: bool) -> Self {
        if self.mirrored && self.left_hand != left_hand {
            self.margins.swap(0, 2);
        }
        self.left_hand = left_hand;
        self
    }

    pub(super) fn text_width(&self) -> f64 {
        (self.width - self.margins[0] - self.margins[2]).max(48.0)
    }

    pub(super) fn text_height(&self) -> f64 {
        (self.height - self.margins[1] - self.margins[3]).max(48.0)
    }
}

/// Converted content in document order.
pub(super) enum Piece {
    Block {
        block: OfficeBlockDto,
        keep_next: bool,
    },
    Table {
        table: OfficeTableDto,
        /// Rows Word last put at the top of a page.
        breaks: Vec<bool>,
        header_rows: usize,
    },
    PageBreak {
        /// Means nothing on a page that is still empty.
        soft: bool,
    },
    ColumnBreak,
    /// Items at fixed positions on the page that holds the next block.
    PageItems {
        order: f64,
        items: Vec<OfficeLayoutItemDto>,
        /// How far the items move sideways on a left-hand page.
        mirror: f64,
    },
    /// Room a floating object takes from the left and right of the text area.
    Narrow {
        left: f64,
        right: f64,
        /// The sides change places on a left-hand page.
        mirrored: bool,
    },
    /// The text continues below this height on a page that is still empty.
    StartBelow(f64),
}

/// Where content is being converted for.
#[derive(Clone, Copy)]
pub(super) struct Scope<'s> {
    /// The part whose relationships the content uses.
    pub(super) part: &'s str,
    pub(super) width: f64,
    /// Set for body text and headers; absolute positions mean nothing elsewhere.
    pub(super) page: Option<PageGeometry>,
    /// Where a header or footer starts on its page. Its drawings are all placed absolutely.
    pub(super) origin: Option<f64>,
    pub(super) page_number: Option<&'s str>,
    pub(super) page_count: Option<usize>,
    table: Option<&'s TablePart>,
    color: Option<Color>,
    depth: usize,
}

impl<'s> Scope<'s> {
    pub(super) fn new(part: &'s str, page: PageGeometry) -> Self {
        Self {
            part,
            width: page.text_width(),
            page: Some(page),
            origin: None,
            page_number: None,
            page_count: None,
            table: None,
            color: None,
            depth: 0,
        }
    }
}

pub(super) struct Converter<'a> {
    pub(super) office: &'a OfficeContext,
    pub(super) package: &'a Package,
    /// Charts and diagrams by part name.
    pub(super) parts: &'a BTreeMap<String, XmlTree<'a>>,
    pub(super) theme: WordTheme<'a>,
    pub(super) styles: &'a Styles<'a>,
    pub(super) numbering: &'a Numbering<'a>,
    pub(super) default_tab: f64,
    /// The line pitch of the section's document grid.
    pub(super) grid: Cell<Option<f64>>,
}

/// Children of a container with content controls and revision marks taken apart.
pub(super) fn flow_children(node: XmlNode<'_>) -> Vec<XmlNode<'_>> {
    fn add<'t>(node: XmlNode<'t>, depth: usize, out: &mut Vec<XmlNode<'t>>) {
        for child in node.children() {
            let inner = match child.name() {
                "sdt" => child.child("sdtContent"),
                "customXml" | "ins" | "moveTo" | "smartTag" => Some(child),
                "AlternateContent" => {
                    let branch = drawable_branch(child);
                    // Drawings keep their wrapper; other choices only hold ordinary content.
                    branch.filter(|branch| branch.any_child(&["drawing", "pict"]).is_none())
                }
                _ => None,
            };
            match inner {
                Some(inner) if depth < 32 => add(inner, depth + 1, out),
                _ => out.push(child),
            }
        }
    }
    let mut out = Vec::new();
    add(node, 0, &mut out);
    out
}

fn drawable_branch(node: XmlNode<'_>) -> Option<XmlNode<'_>> {
    alternate_content(node, |requires| {
        matches!(
            requires,
            "wps" | "wpg" | "wpc" | "wp14" | "w14" | "w15" | "w16"
        )
    })
}

/// Fields that are open at the moment, innermost last.
#[derive(Default)]
struct FieldState {
    open: Vec<Field>,
}

#[derive(Default)]
struct Field {
    instruction: String,
    in_result: bool,
    /// Text that replaces the stored result.
    replacement: Option<String>,
}

impl FieldState {
    fn hides_text(&self) -> bool {
        self.open
            .iter()
            .any(|field| !field.in_result || field.replacement.is_some())
    }
}

fn field_value(instruction: &str, scope: &Scope<'_>) -> Option<String> {
    match instruction
        .split_whitespace()
        .next()?
        .to_ascii_uppercase()
        .as_str()
    {
        "PAGE" => scope.page_number.map(str::to_string),
        "NUMPAGES" | "SECTIONPAGES" => scope.page_count.map(|count| count.to_string()),
        _ => None,
    }
}

#[derive(Clone, Copy, PartialEq)]
enum TabTarget {
    Main,
    Center,
    End,
}

/// A tab whose width depends on the text after it.
struct PendingTab {
    run: usize,
    start: f64,
    stop: f64,
    alignment: TabAlignment,
    leader: Option<char>,
}

/// One paragraph while its content is read.
struct ParagraphBuilder<'p> {
    props: &'p ParagraphProps,
    base: &'p CharacterStyle,
    width: f64,
    left: f64,
    right: f64,
    first_line: f64,
    before: f64,
    after: f64,
    bullet: Option<OfficeRunDto>,
    runs: Vec<OfficeRunDto>,
    center_runs: Vec<OfficeRunDto>,
    end_runs: Vec<OfficeRunDto>,
    leader: bool,
    target: TabTarget,
    pending_tab: Option<PendingTab>,
    pictures: Vec<Picture>,
    /// Some of the paragraph is already on an earlier page.
    continued: bool,
    has_output: bool,
    characters: usize,
}

impl ParagraphBuilder<'_> {
    fn available(&self) -> f64 {
        (self.width - self.left - self.right).max(16.0)
    }

    /// The estimated position on the current line, from the paragraph's left edge.
    fn position(&self) -> f64 {
        let start = if self.bullet.is_some() || self.continued {
            0.0
        } else {
            self.first_line
        };
        let tail = self
            .runs
            .iter()
            .rposition(|run| run.text.contains('\n'))
            .unwrap_or(0);
        let mut width = 0.0;
        let mut wrapped = false;
        for run in &self.runs[tail..] {
            let text = match run.text.rsplit_once('\n') {
                Some((_, rest)) => {
                    width = 0.0;
                    wrapped = true;
                    rest
                }
                None => run.text.as_str(),
            };
            width += text_width(text, run.font_size);
        }
        (if wrapped { width } else { start + width }) % self.available().max(1.0)
    }

    fn push(&mut self, run: OfficeRunDto) {
        self.characters += run.text.chars().count();
        if self.characters > MAX_PARAGRAPH_CHARS {
            return;
        }
        match self.target {
            TabTarget::Main => push_run(&mut self.runs, run),
            TabTarget::Center => push_run(&mut self.center_runs, run),
            TabTarget::End => push_run(&mut self.end_runs, run),
        }
    }

    fn resolve_pending_tab(&mut self) {
        let Some(tab) = self.pending_tab.take() else {
            return;
        };
        let following = runs_width(self.runs.get(tab.run + 1..).unwrap_or_default());
        let share = if tab.alignment == TabAlignment::Center {
            0.5
        } else {
            1.0
        };
        let width = (tab.stop - tab.start - following * share).max(4.0);
        if let Some(run) = self.runs.get_mut(tab.run) {
            run.text = filler(width, run.font_size, tab.leader);
        }
    }

    fn tab(&mut self, characters: &CharacterStyle, default_tab: f64) {
        self.resolve_pending_tab();
        if self.target != TabTarget::Main {
            // A tab past the centred text leads to the end of the line.
            self.target = TabTarget::End;
            return;
        }
        let position = self.position() + self.left;
        let stop = self
            .props
            .tabs
            .iter()
            .find(|stop| stop.position > position + 1.0);
        let edge = self.width - self.right;
        match stop {
            Some(stop) if stop.alignment != TabAlignment::Left => {
                let is_center = stop.alignment == TabAlignment::Center;
                let anchor = if is_center {
                    (self.left + edge) / 2.0
                } else {
                    edge
                };
                if (stop.position - anchor).abs() < self.width * 0.12 {
                    self.target = if is_center {
                        TabTarget::Center
                    } else {
                        TabTarget::End
                    };
                    self.leader = stop.leader.is_some();
                    return;
                }
                let run = OfficeRunDto {
                    text: "\u{2009}".to_string(),
                    ..characters.run("\u{2009}", 1.0)
                };
                self.runs.push(run);
                self.pending_tab = Some(PendingTab {
                    run: self.runs.len() - 1,
                    start: position,
                    stop: stop.position,
                    alignment: stop.alignment,
                    leader: stop.leader,
                });
            }
            _ => {
                let next = stop.map_or_else(
                    || ((position / default_tab).floor() + 1.0) * default_tab,
                    |stop| stop.position,
                );
                let mut run = characters.run("\u{2003}", 1.0);
                run.text = filler(
                    next - position,
                    run.font_size,
                    stop.and_then(|stop| stop.leader),
                );
                self.push(run);
            }
        }
    }
}

/// Spaces, or a leader, about this wide.
fn filler(width: f64, size: f64, leader: Option<char>) -> String {
    let width = width.clamp(0.0, 4_000.0);
    if let Some(leader) = leader {
        let character = text_width(leader.encode_utf8(&mut [0; 4]), size).max(1.0);
        return leader.to_string().repeat((width / character) as usize);
    }
    let size = size.max(1.0);
    let ems = (width / size).floor();
    let thin = ((width - ems * size) / (size * 0.2)).round().max(0.0);
    let mut text = "\u{2003}".repeat(ems as usize);
    text.push_str(&"\u{2009}".repeat(thin as usize));
    if text.is_empty() {
        text.push('\u{2009}');
    }
    text
}

impl<'a> Converter<'a> {
    /// Converts a paragraph or table.
    pub(super) fn block(
        &self,
        node: XmlNode<'_>,
        neighbours: [Option<XmlNode<'_>>; 2],
        scope: &Scope<'_>,
        pieces: &mut Vec<Piece>,
    ) -> OfficeResult<()> {
        self.office.check_cancelled()?;
        match node.name() {
            "p" => self.paragraph(node, neighbours, scope, pieces),
            "tbl" => {
                if scope.depth >= MAX_NESTING {
                    return Ok(());
                }
                self.table(node, scope, pieces)
            }
            "oMathPara" | "oMath" => {
                let mut run = self.styles.defaults.characters.run(&math_text(node), 1.0);
                run.font = Some("Cambria Math".to_string());
                pieces.push(paragraph_piece(OfficeParagraphDto {
                    runs: vec![run],
                    alignment: Some("center"),
                    ..OfficeParagraphDto::default()
                }));
                Ok(())
            }
            _ => Ok(()),
        }
    }

    /// Converts a header, table cell or text box, where nothing can break across pages.
    pub(super) fn container(
        &self,
        node: XmlNode<'_>,
        scope: &Scope<'_>,
    ) -> OfficeResult<(Vec<OfficeBlockDto>, Vec<OfficeLayoutItemDto>)> {
        let children = flow_children(node);
        let mut pieces = Vec::new();
        for (index, child) in children.iter().enumerate() {
            let neighbours = [
                index.checked_sub(1).map(|index| children[index]),
                children.get(index + 1).copied(),
            ];
            self.block(*child, neighbours, scope, &mut pieces)?;
        }
        let mut blocks = Vec::new();
        let mut placed = Vec::new();
        for piece in pieces {
            match piece {
                Piece::Block { block, .. } => blocks.push(block),
                Piece::Table { table, .. } => blocks.push(OfficeBlockDto {
                    table: Some(Box::new(table)),
                    ..OfficeBlockDto::default()
                }),
                Piece::PageItems { items, .. } => placed.extend(items),
                _ => {}
            }
        }
        Ok((blocks, placed))
    }

    fn paragraph(
        &self,
        node: XmlNode<'_>,
        neighbours: [Option<XmlNode<'_>>; 2],
        scope: &Scope<'_>,
        pieces: &mut Vec<Piece>,
    ) -> OfficeResult<()> {
        let own = node.child("pPr");
        let style_of = |node: XmlNode<'_>| {
            let id = node
                .path(&["pPr", "pStyle"])
                .and_then(|style| style.attr("val"));
            self.styles.paragraph_style_id(id.as_deref())
        };
        let style_id = style_of(node);
        let style = style_id
            .as_deref()
            .map(|id| self.styles.resolve(id, self.numbering));

        let mut props = self.styles.defaults.paragraph.clone();
        let mut base = self.styles.defaults.characters.clone();
        if let Some(color) = scope.color {
            base.color = Some(color);
        }
        if let Some(table) = scope.table {
            props.overlay(&table.paragraph);
            base.overlay(&table.characters);
        }
        if let Some(style) = &style {
            props.overlay(&style.paragraph);
            base.overlay(&style.characters);
        }
        let direct = own
            .map(|node| self.theme.paragraph(node))
            .unwrap_or_default();
        if let Some(id) = direct.number_id {
            let level = direct.number_level.or(props.number_level).unwrap_or(0);
            if let Some(node) = self.numbering.paragraph(id, level) {
                props.overlay(&self.theme.paragraph(node));
            } else if id == 0 {
                // Number 0 takes the paragraph out of its style's list.
                props.left = None;
                props.first_line = None;
            }
        }
        props.overlay(&direct);

        let mark = {
            let mut mark = base.clone();
            if let Some(node) = own.and_then(|node| node.child("rPr")) {
                mark.overlay(&self.theme.characters(node));
            }
            mark
        };
        let contextual = props.contextual == Some(true);
        let same_style = |neighbour: Option<XmlNode<'_>>| {
            neighbour.is_some_and(|node| node.is("p") && style_of(node) == style_id)
        };
        let spacing = |lines: Option<f64>, fixed: Option<f64>| match lines {
            // Hundredths of a line win over the fixed value, as in Word.
            Some(lines) if lines > 0.0 => {
                lines * self.grid.get().unwrap_or(12.0 * DIPS_PER_POINT * 1.3)
            }
            _ => fixed.unwrap_or(0.0),
        };
        let font_size = mark.size.unwrap_or(10.0) * DIPS_PER_POINT;
        let mut builder = ParagraphBuilder {
            base: &base,
            width: scope.width,
            left: props.left.unwrap_or(0.0),
            right: props.right.unwrap_or(0.0),
            first_line: match props.first_line_characters {
                Some(characters) if characters != 0.0 => characters * font_size,
                _ => props.first_line.unwrap_or(0.0),
            },
            before: if contextual && same_style(neighbours[0]) {
                0.0
            } else {
                spacing(props.before_lines, props.before)
            },
            after: if contextual && same_style(neighbours[1]) {
                0.0
            } else {
                spacing(props.after_lines, props.after)
            },
            props: &props,
            bullet: None,
            runs: Vec::new(),
            center_runs: Vec::new(),
            end_runs: Vec::new(),
            leader: false,
            target: TabTarget::Main,
            pending_tab: None,
            pictures: Vec::new(),
            continued: false,
            has_output: false,
            characters: 0,
        };
        if props.page_break_before == Some(true) && scope.page.is_some() {
            pieces.push(Piece::PageBreak { soft: true });
        }
        if let Some(id) = props.number_id.filter(|id| *id > 0) {
            self.add_marker(id, props.number_level.unwrap_or(0), &mark, &mut builder);
        }

        let mut fields = FieldState::default();
        self.inline_content(node, scope, &mut builder, &mut fields, pieces, 0)?;
        self.finish(&mut builder, pieces);

        let holds_section = own.is_some_and(|node| node.child("sectPr").is_some());
        if !builder.has_output && !holds_section {
            // An empty paragraph still takes a line.
            builder.runs.push(mark.run(" ", 1.0));
            builder.bullet = None;
            self.flush_text(&mut builder, pieces);
        }
        Ok(())
    }

    fn add_marker(
        &self,
        id: u32,
        level: usize,
        mark: &CharacterStyle,
        builder: &mut ParagraphBuilder<'_>,
    ) {
        let Some(marker) = self.numbering.next(id, level) else {
            return;
        };
        if marker.text.trim().is_empty() {
            return;
        }
        let mut characters = mark.clone();
        characters.underline = None;
        if let Some(node) = marker.characters {
            let mut own = self.theme.characters(node);
            // Symbol fonts were replaced along with their characters.
            own.latin = own.latin.filter(|font| !is_symbol_font(font));
            characters.overlay(&own);
        }
        let run = characters.run(&marker.text, 1.0);
        let width = text_width(&run.text, run.font_size);
        if marker.suffix == Suffix::Tab && builder.first_line < 0.0 && width <= -builder.first_line
        {
            builder.bullet = Some(run);
            return;
        }
        let gap = match marker.suffix {
            Suffix::Nothing => String::new(),
            Suffix::Space => " ".to_string(),
            Suffix::Tab => {
                let position = builder.left + builder.first_line + width;
                let stop = builder
                    .props
                    .tabs
                    .iter()
                    .map(|stop| stop.position)
                    .chain((builder.first_line < 0.0).then_some(builder.left))
                    .find(|stop| *stop > position + 1.0)
                    .unwrap_or_else(|| {
                        ((position / self.default_tab).floor() + 1.0) * self.default_tab
                    });
                filler(stop - position, run.font_size, None)
            }
        };
        builder.runs.push(OfficeRunDto {
            text: format!("{}{gap}", run.text),
            ..run
        });
    }

    fn inline_content(
        &self,
        node: XmlNode<'_>,
        scope: &Scope<'_>,
        builder: &mut ParagraphBuilder<'_>,
        fields: &mut FieldState,
        pieces: &mut Vec<Piece>,
        depth: usize,
    ) -> OfficeResult<()> {
        if depth > 32 {
            return Ok(());
        }
        for child in node.children() {
            match child.name() {
                "r" => self.run(child, scope, builder, fields, pieces)?,
                "hyperlink" | "ins" | "moveTo" | "smartTag" | "customXml" | "dir" | "bdo" => {
                    self.inline_content(child, scope, builder, fields, pieces, depth + 1)?;
                }
                "sdt" => {
                    if let Some(content) = child.child("sdtContent") {
                        self.inline_content(content, scope, builder, fields, pieces, depth + 1)?;
                    }
                }
                "fldSimple" => {
                    let value = child
                        .attr("instr")
                        .and_then(|instruction| field_value(&instruction, scope));
                    match value {
                        Some(value) => {
                            let run = child.child("r").and_then(|run| run.child("rPr"));
                            let characters = self.run_style(run, builder.base);
                            builder.push(characters.run(&value, 1.0));
                        }
                        None => {
                            self.inline_content(child, scope, builder, fields, pieces, depth + 1)?;
                        }
                    }
                }
                "oMath" | "oMathPara" => {
                    let mut run = builder.base.run(&math_text(child), 1.0);
                    run.font = Some("Cambria Math".to_string());
                    builder.push(run);
                }
                _ => {}
            }
        }
        Ok(())
    }

    fn run_style(&self, node: Option<XmlNode<'_>>, base: &CharacterStyle) -> CharacterStyle {
        let mut characters = base.clone();
        if let Some(node) = node {
            if let Some(id) = node.child("rStyle").and_then(|style| style.attr("val")) {
                characters.overlay(&self.styles.resolve(&id, self.numbering).characters);
            }
            characters.overlay(&self.theme.characters(node));
        }
        characters
    }

    fn run(
        &self,
        node: XmlNode<'_>,
        scope: &Scope<'_>,
        builder: &mut ParagraphBuilder<'_>,
        fields: &mut FieldState,
        pieces: &mut Vec<Piece>,
    ) -> OfficeResult<()> {
        let properties = node.child("rPr");
        if properties.is_some_and(|node| super::styles::toggle(node, "vanish") == Some(true)) {
            return Ok(());
        }
        let characters = self.run_style(properties, builder.base);
        for child in node.children() {
            let text = match child.name() {
                "fldChar" => {
                    match child.attr("fldCharType").as_deref() {
                        Some("begin") => fields.open.push(Field::default()),
                        Some("separate") => {
                            if let Some(field) = fields.open.last_mut() {
                                field.replacement = field_value(&field.instruction, scope);
                                field.in_result = true;
                            }
                        }
                        Some("end") => {
                            if let Some(field) = fields.open.pop() {
                                let value = field
                                    .replacement
                                    .or_else(|| field_value(&field.instruction, scope));
                                if let Some(value) = value.filter(|_| !fields.hides_text()) {
                                    builder.push(characters.run(&value, 1.0));
                                }
                            }
                        }
                        _ => {}
                    }
                    continue;
                }
                "instrText" => {
                    if let Some(field) = fields.open.last_mut() {
                        if field.instruction.len() < 1_024 {
                            field.instruction.push_str(&child.text());
                        }
                    }
                    continue;
                }
                "lastRenderedPageBreak" if scope.page.is_some() && scope.origin.is_none() => {
                    self.break_page(true, builder, pieces);
                    continue;
                }
                _ if fields.hides_text() => continue,
                "t" => {
                    let text = child.text();
                    if child.attr("space").as_deref() == Some("preserve") {
                        text
                    } else {
                        text.trim().to_string()
                    }
                }
                "tab" => {
                    builder.tab(&characters, self.default_tab);
                    continue;
                }
                "ptab" => {
                    builder.resolve_pending_tab();
                    builder.target = match child.attr("alignment").as_deref() {
                        Some("center") => TabTarget::Center,
                        Some("right") => TabTarget::End,
                        _ => TabTarget::Main,
                    };
                    builder.leader = leader_character(child.attr("leader").as_deref()).is_some();
                    continue;
                }
                "br" => match child.attr("type").as_deref() {
                    Some("page") => {
                        if scope.page.is_some() && scope.origin.is_none() {
                            self.break_page(false, builder, pieces);
                        }
                        continue;
                    }
                    Some("column") => {
                        self.finish(builder, pieces);
                        pieces.push(Piece::ColumnBreak);
                        continue;
                    }
                    _ => "\n".to_string(),
                },
                "cr" => "\n".to_string(),
                "noBreakHyphen" => "\u{2011}".to_string(),
                "sym" => {
                    let font = child.attr("font");
                    let character = child
                        .attr("char")
                        .and_then(|value| u32::from_str_radix(&value, 16).ok())
                        .and_then(char::from_u32);
                    character
                        .map(|ch| symbol_text(ch.encode_utf8(&mut [0; 4]), font.as_deref()))
                        .unwrap_or_default()
                }
                "footnoteReference" | "endnoteReference" => {
                    let number = child.number("id").unwrap_or(0.0);
                    if number > 0.0 {
                        format!("{number:.0}")
                    } else {
                        String::new()
                    }
                }
                "ruby" => child
                    .child("rubyBase")
                    .into_iter()
                    .flat_map(XmlNode::children)
                    .filter_map(|run| run.child("t"))
                    .map(XmlNode::text)
                    .collect(),
                "drawing" => {
                    self.drawing(child, &characters, scope, builder, pieces)?;
                    continue;
                }
                "AlternateContent" => {
                    let branch = drawable_branch(child);
                    for node in branch.into_iter().flat_map(XmlNode::children) {
                        match node.name() {
                            "drawing" => {
                                self.drawing(node, &characters, scope, builder, pieces)?;
                            }
                            "pict" => {
                                self.vector_markup(node, &characters, scope, builder, pieces)?
                            }
                            _ => {}
                        }
                    }
                    continue;
                }
                "pict" | "object" => {
                    self.vector_markup(child, &characters, scope, builder, pieces)?;
                    continue;
                }
                _ => continue,
            };
            if !text.is_empty() && self.package.take_element() {
                self.flush_pictures(builder, pieces);
                for run in characters.runs(&text, 1.0) {
                    builder.push(run);
                }
            }
        }
        Ok(())
    }

    fn break_page(
        &self,
        rendered: bool,
        builder: &mut ParagraphBuilder<'_>,
        pieces: &mut Vec<Piece>,
    ) {
        let has_text = builder
            .runs
            .iter()
            .chain(&builder.end_runs)
            .any(|run| !run.text.trim().is_empty());
        if has_text || !builder.pictures.is_empty() {
            self.finish(builder, pieces);
        } else {
            builder
                .runs
                .retain(|run| !run.text.trim_matches('\n').is_empty());
        }
        pieces.push(Piece::PageBreak { soft: rendered });
        // The page break itself is all an otherwise empty paragraph has to show.
        builder.has_output |= !rendered;
    }

    /// Emits what the builder still holds.
    fn finish(&self, builder: &mut ParagraphBuilder<'_>, pieces: &mut Vec<Piece>) {
        self.flush_pictures(builder, pieces);
        let is_empty = builder.runs.is_empty()
            && builder.center_runs.is_empty()
            && builder.end_runs.is_empty();
        if !is_empty {
            self.flush_text(builder, pieces);
        }
    }

    fn flush_text(&self, builder: &mut ParagraphBuilder<'_>, pieces: &mut Vec<Piece>) {
        builder.resolve_pending_tab();
        let props = builder.props;
        let runs = std::mem::take(&mut builder.runs);
        let center_runs = std::mem::take(&mut builder.center_runs);
        let end_runs = std::mem::take(&mut builder.end_runs);
        let natural = natural_line_height(&runs)
            .max(natural_line_height(&center_runs))
            .max(natural_line_height(&end_runs));
        let on_grid = match self
            .grid
            .get()
            .filter(|_| props.snap_to_grid != Some(false))
        {
            Some(pitch) if pitch > 1.0 => Some((natural / pitch - 0.02).ceil().max(1.0) * pitch),
            _ => None,
        };
        let (line_height, line_height_exact) = match props.line {
            Some(LineSpacing::Exact(height)) => (height, true),
            Some(LineSpacing::AtLeast(height)) => (height.max(on_grid.unwrap_or(0.0)), false),
            Some(LineSpacing::Multiple(share)) if (share - 1.0).abs() > 0.005 => {
                (on_grid.unwrap_or(natural) * share, share < 1.0)
            }
            _ => (on_grid.unwrap_or(0.0), false),
        };
        let borders = props.borders.clone().map(Option::flatten);
        let has_borders = borders.iter().any(Option::is_some);
        let paragraph = OfficeParagraphDto {
            runs,
            center_runs,
            end_runs,
            leader: builder.leader,
            bullet: if builder.continued {
                None
            } else {
                builder.bullet.take()
            },
            alignment: props.alignment.filter(|value| *value != "left"),
            left: round(builder.left),
            right: round(builder.right),
            first_line: if builder.continued {
                0.0
            } else {
                round(builder.first_line)
            },
            space_before: if builder.continued {
                0.0
            } else {
                round(builder.before.max(0.0))
            },
            space_after: round(builder.after.max(0.0)),
            line_height: round(line_height),
            line_height_exact,
            fill_color: props.fill.flatten().map(Color::hex),
            borders: has_borders.then_some(borders),
        };
        builder.target = TabTarget::Main;
        builder.leader = false;
        builder.continued = true;
        builder.has_output = true;
        pieces.push(Piece::Block {
            block: OfficeBlockDto {
                paragraph: Some(Box::new(paragraph)),
                ..OfficeBlockDto::default()
            },
            keep_next: props.keep_next == Some(true),
        });
    }
}

fn is_symbol_font(font: &str) -> bool {
    let font = font.to_ascii_lowercase();
    font.contains("wingdings") || font.contains("webdings") || font == "symbol"
}

fn paragraph_piece(paragraph: OfficeParagraphDto) -> Piece {
    Piece::Block {
        block: OfficeBlockDto {
            paragraph: Some(Box::new(paragraph)),
            ..OfficeBlockDto::default()
        },
        keep_next: false,
    }
}
