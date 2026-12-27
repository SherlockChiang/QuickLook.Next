//! Word formatting: paragraph, character and table styles with their inheritance.
use std::cell::RefCell;
use std::collections::BTreeMap;
use std::rc::Rc;

use super::super::super::types::OfficeBorderDto;
use super::super::drawing_text::{CharacterStyle, DIPS_PER_POINT};
use super::super::geometry::round;
use super::super::theme::{named_color, safe_font_name, Color, Palette};
use super::super::xml::{parse_flag, XmlNode};
use super::numbering::Numbering;

pub(super) const TWIPS_PER_DIP: f64 = 15.0;
const MAX_STYLE_DEPTH: usize = 16;
/// What Word uses for `beforeAutospacing` and `afterAutospacing`.
const AUTO_SPACING: f64 = 14.0 * DIPS_PER_POINT;

pub(super) fn dips(node: XmlNode<'_>, name: &str) -> Option<f64> {
    node.number(name)
        .map(|value| (value / TWIPS_PER_DIP).clamp(-10_000.0, 10_000.0))
}

/// An on/off property: present without a value means on.
pub(super) fn toggle(parent: XmlNode<'_>, name: &str) -> Option<bool> {
    let node = parent.child(name)?;
    Some(
        node.attr("val")
            .is_none_or(|value| parse_flag(&value).unwrap_or(true)),
    )
}

fn value_of(parent: XmlNode<'_>, name: &str) -> Option<String> {
    parent
        .child(name)?
        .attr("val")
        .map(|value| value.into_owned())
}

/// What the Word reader needs from the theme and the settings part.
#[derive(Clone, Copy)]
pub(super) struct WordTheme<'a> {
    pub(super) palette: Palette<'a>,
    /// The theme's script tag for East Asian text, such as `Hans`.
    pub(super) script: &'static str,
}

impl WordTheme<'_> {
    /// A colour from `val`, or from the theme when Word left the value open.
    fn color(&self, node: XmlNode<'_>, value: &str, theme: &str) -> Option<Color> {
        let own = node.attr(value);
        if let Some(color) = own.as_deref().and_then(Color::from_hex) {
            return Some(color);
        }
        let name = node.attr(theme)?;
        let name = match name.as_ref() {
            "text1" | "dark1" => "tx1",
            "text2" | "dark2" => "tx2",
            "background1" | "light1" => "bg1",
            "background2" | "light2" => "bg2",
            "hyperlink" => "hlink",
            "followedHyperlink" => "folHlink",
            name => name,
        };
        let color = self.palette.scheme(name)?;
        let amount = |name: &str| {
            let value = node.attr(name)?;
            Some(f64::from(u8::from_str_radix(&value, 16).ok()?) / 255.0)
        };
        Some(
            match (
                amount(&format!("{theme}Tint")),
                amount(&format!("{theme}Shade")),
            ) {
                (Some(tint), _) => Color::WHITE.mix(color, tint),
                (_, Some(shade)) => Color::BLACK.mix(color, shade),
                _ => color,
            },
        )
    }

    /// The fill of a `shd`; `Some(None)` clears an inherited one.
    pub(super) fn shading(&self, parent: XmlNode<'_>) -> Option<Option<Color>> {
        let node = parent.child("shd")?;
        let fill = self.color(node, "fill", "themeFill");
        let pattern = node.attr("val");
        let share = pattern
            .as_deref()
            .and_then(|value| value.strip_prefix("pct"))
            .and_then(|value| value.parse::<f64>().ok())
            .map(|value| (value / 100.0).clamp(0.0, 1.0));
        Some(match (pattern.as_deref(), share) {
            (Some("solid"), _) => self
                .color(node, "color", "themeColor")
                .or(Some(Color::BLACK)),
            (_, Some(share)) => {
                let ink = self
                    .color(node, "color", "themeColor")
                    .unwrap_or(Color::BLACK);
                Some(fill.unwrap_or(Color::WHITE).mix(ink, share))
            }
            _ => fill,
        })
    }

    fn border(&self, node: XmlNode<'_>) -> Option<OfficeBorderDto> {
        let kind = node.attr("val")?;
        if matches!(kind.as_ref(), "nil" | "none") {
            return None;
        }
        // Eighths of a point.
        let width = node.number("sz").unwrap_or(4.0) / 8.0 * DIPS_PER_POINT;
        let width = if matches!(kind.as_ref(), "double" | "triple") {
            width * 2.0
        } else {
            width
        };
        Some(OfficeBorderDto {
            color: self
                .color(node, "color", "themeColor")
                .unwrap_or(Color::BLACK)
                .hex(),
            width: round(width.clamp(0.5, 12.0)),
        })
    }

    pub(super) fn borders<const N: usize>(
        &self,
        parent: Option<XmlNode<'_>>,
        names: [&[&str]; N],
    ) -> [BorderSetting; N] {
        names.map(|names| {
            parent
                .and_then(|parent| parent.any_child(names))
                .map(|node| self.border(node))
        })
    }

    fn font(&self, node: XmlNode<'_>, theme_names: [&str; 2], names: [&str; 2]) -> Option<String> {
        theme_names
            .iter()
            .find_map(|name| {
                let value = node.attr(name)?;
                let group = if value.starts_with("major") {
                    "mj"
                } else {
                    "mn"
                };
                let kind = if value.ends_with("EastAsia") {
                    "ea"
                } else {
                    "lt"
                };
                self.palette
                    .theme
                    .font(&format!("+{group}-{kind}"), self.script)
            })
            .or_else(|| {
                names
                    .iter()
                    .find_map(|name| safe_font_name(&node.attr(name)?))
            })
    }

    pub(super) fn characters(&self, node: XmlNode<'_>) -> CharacterStyle {
        let fonts = node.child("rFonts");
        let highlight = node
            .child("highlight")
            .and_then(|node| node.attr("val"))
            .and_then(|name| named_color(&name));
        CharacterStyle {
            size: node
                .child("sz")
                .and_then(|node| node.number("val"))
                .map(|size| (size / 2.0).clamp(1.0, 400.0)),
            bold: toggle(node, "b"),
            italic: toggle(node, "i"),
            underline: node
                .child("u")
                .map(|node| node.attr("val").is_none_or(|value| value != "none")),
            strike: toggle(node, "strike").or_else(|| toggle(node, "dstrike")),
            capitals: toggle(node, "caps"),
            small_capitals: toggle(node, "smallCaps"),
            color: node.child("color").map(|node| {
                self.color(node, "val", "themeColor")
                    .unwrap_or(Color::BLACK)
            }),
            highlight: highlight.or_else(|| self.shading(node).flatten()),
            latin: fonts
                .and_then(|node| self.font(node, ["asciiTheme", "hAnsiTheme"], ["ascii", "hAnsi"])),
            east_asian: fonts
                .and_then(|node| self.font(node, ["eastAsiaTheme"; 2], ["eastAsia"; 2])),
            baseline: node
                .child("vertAlign")
                .and_then(|node| node.attr("val"))
                .map(|value| match value.as_ref() {
                    "superscript" => 0.3,
                    "subscript" => -0.25,
                    _ => 0.0,
                }),
        }
    }

    pub(super) fn paragraph(&self, node: XmlNode<'_>) -> ParagraphProps {
        let indent = node.child("ind");
        let spacing = node.child("spacing");
        let either = |node: Option<XmlNode<'_>>, names: [&str; 2]| {
            names.iter().find_map(|name| dips(node?, name))
        };
        let lines = |name: &str| {
            spacing
                .and_then(|node| node.number(name))
                .map(|value| value / 100.0)
        };
        let auto = |name: &str| spacing.and_then(|node| node.flag(name));
        let numbering = node.child("numPr");
        let number = |name: &str| {
            numbering
                .and_then(|node| node.child(name))
                .and_then(|node| node.number("val"))
        };
        let hanging = either(indent, ["hanging"; 2]).map(|value| -value);
        let characters = |name: &str| {
            indent
                .and_then(|node| node.number(name))
                .map(|value| value / 100.0)
        };
        ParagraphProps {
            alignment: value_of(node, "jc").map(|value| match value.as_str() {
                "center" => "center",
                "right" | "end" => "right",
                "both" | "distribute" | "thaiDistribute" => "justify",
                _ => "left",
            }),
            left: either(indent, ["left", "start"]),
            right: either(indent, ["right", "end"]),
            first_line: hanging.or_else(|| either(indent, ["firstLine"; 2])),
            first_line_characters: characters("hangingChars")
                .map(|value| -value)
                .or_else(|| characters("firstLineChars")),
            before: match auto("beforeAutospacing") {
                Some(true) => Some(AUTO_SPACING),
                _ => either(spacing, ["before"; 2]),
            },
            after: match auto("afterAutospacing") {
                Some(true) => Some(AUTO_SPACING),
                _ => either(spacing, ["after"; 2]),
            },
            before_lines: lines("beforeLines"),
            after_lines: lines("afterLines"),
            line: spacing.and_then(|node| {
                let value = node.number("line")?.abs();
                Some(match node.attr("lineRule").as_deref() {
                    Some("exact") => LineSpacing::Exact(value / TWIPS_PER_DIP),
                    Some("atLeast") => LineSpacing::AtLeast(value / TWIPS_PER_DIP),
                    _ => LineSpacing::Multiple((value / 240.0).clamp(0.1, 20.0)),
                })
            }),
            contextual: toggle(node, "contextualSpacing"),
            number_id: number("numId").map(|value| value.max(0.0) as u32),
            number_level: number("ilvl").map(|value| (value.max(0.0) as usize).min(8)),
            borders: self.borders(
                node.child("pBdr"),
                [&["left", "start"], &["top"], &["right", "end"], &["bottom"]],
            ),
            fill: self.shading(node),
            tabs: node
                .child("tabs")
                .into_iter()
                .flat_map(XmlNode::children)
                .filter_map(TabStop::parse)
                .take(64)
                .collect(),
            page_break_before: toggle(node, "pageBreakBefore"),
            keep_next: toggle(node, "keepNext"),
            snap_to_grid: toggle(node, "snapToGrid"),
        }
    }
}

/// `None` when unset, `Some(None)` when explicitly without a line.
pub(super) type BorderSetting = Option<Option<OfficeBorderDto>>;

pub(super) fn overlay_border(target: &mut BorderSetting, over: &BorderSetting) {
    if over.is_some() {
        target.clone_from(over);
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub(super) enum LineSpacing {
    Multiple(f64),
    Exact(f64),
    AtLeast(f64),
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub(super) enum TabAlignment {
    Left,
    Center,
    Right,
    Clear,
}

#[derive(Clone, Copy, Debug)]
pub(super) struct TabStop {
    pub(super) position: f64,
    pub(super) alignment: TabAlignment,
    pub(super) leader: Option<char>,
}

impl TabStop {
    fn parse(node: XmlNode<'_>) -> Option<Self> {
        Some(Self {
            position: dips(node, "pos")?,
            alignment: match node.attr("val")?.as_ref() {
                "center" => TabAlignment::Center,
                "right" | "end" | "decimal" => TabAlignment::Right,
                "clear" => TabAlignment::Clear,
                "bar" => return None,
                _ => TabAlignment::Left,
            },
            leader: leader_character(node.attr("leader").as_deref()),
        })
    }
}

pub(super) fn leader_character(name: Option<&str>) -> Option<char> {
    match name? {
        "dot" | "middleDot" => Some('.'),
        "underscore" | "heavy" => Some('_'),
        "hyphen" => Some('-'),
        _ => None,
    }
}

#[derive(Clone, Default)]
pub(super) struct ParagraphProps {
    pub(super) alignment: Option<&'static str>,
    pub(super) left: Option<f64>,
    pub(super) right: Option<f64>,
    /// Negative for a hanging indent.
    pub(super) first_line: Option<f64>,
    pub(super) first_line_characters: Option<f64>,
    pub(super) before: Option<f64>,
    pub(super) after: Option<f64>,
    pub(super) before_lines: Option<f64>,
    pub(super) after_lines: Option<f64>,
    pub(super) line: Option<LineSpacing>,
    pub(super) contextual: Option<bool>,
    pub(super) number_id: Option<u32>,
    pub(super) number_level: Option<usize>,
    pub(super) borders: [BorderSetting; 4],
    pub(super) fill: Option<Option<Color>>,
    pub(super) tabs: Vec<TabStop>,
    pub(super) page_break_before: Option<bool>,
    pub(super) keep_next: Option<bool>,
    pub(super) snap_to_grid: Option<bool>,
}

impl ParagraphProps {
    pub(super) fn overlay(&mut self, over: &Self) {
        // A new indent in one unit replaces an inherited one in the other.
        if over.first_line.is_some() && over.first_line_characters.is_none() {
            self.first_line_characters = None;
        }
        macro_rules! set {
            ($($field:ident),+) => {
                $(if over.$field.is_some() { self.$field.clone_from(&over.$field); })+
            };
        }
        set!(
            alignment,
            left,
            right,
            first_line,
            first_line_characters,
            before,
            after,
            before_lines,
            after_lines,
            line,
            contextual,
            number_id,
            number_level,
            fill,
            page_break_before,
            keep_next,
            snap_to_grid
        );
        for (border, over) in self.borders.iter_mut().zip(&over.borders) {
            overlay_border(border, over);
        }
        for tab in &over.tabs {
            self.tabs
                .retain(|existing| (existing.position - tab.position).abs() > 0.5);
            if tab.alignment != TabAlignment::Clear {
                self.tabs.push(*tab);
            }
        }
        self.tabs
            .sort_by(|left, right| left.position.total_cmp(&right.position));
    }
}

#[derive(Clone, Default)]
pub(super) struct ResolvedStyle {
    pub(super) paragraph: ParagraphProps,
    pub(super) characters: CharacterStyle,
}

/// One part of a table style, such as its header row.
#[derive(Clone, Default)]
pub(super) struct TablePart {
    pub(super) paragraph: ParagraphProps,
    pub(super) characters: CharacterStyle,
    pub(super) fill: Option<Option<Color>>,
    /// Left, top, right, bottom, then the inner horizontal and vertical lines.
    pub(super) borders: [BorderSetting; 6],
    /// Cell padding: left, top, right, bottom.
    pub(super) padding: [Option<f64>; 4],
}

pub(super) const TABLE_BORDERS: [&[&str]; 6] = [
    &["left", "start"],
    &["top"],
    &["right", "end"],
    &["bottom"],
    &["insideH"],
    &["insideV"],
];

pub(super) fn cell_padding(node: Option<XmlNode<'_>>) -> [Option<f64>; 4] {
    [
        &["left", "start"][..],
        &["top"],
        &["right", "end"],
        &["bottom"],
    ]
    .map(|names| {
        node.and_then(|node| node.any_child(names))
            .and_then(|node| dips(node, "w"))
            .map(|value| value.max(0.0))
    })
}

impl TablePart {
    fn parse(node: XmlNode<'_>, theme: WordTheme<'_>) -> Self {
        let table = node.child("tblPr");
        let cell = node.child("tcPr");
        let mut borders = theme.borders(
            table.and_then(|node| node.child("tblBorders")),
            TABLE_BORDERS,
        );
        let cell_borders =
            theme.borders(cell.and_then(|node| node.child("tcBorders")), TABLE_BORDERS);
        for (border, over) in borders.iter_mut().zip(&cell_borders) {
            overlay_border(border, over);
        }
        Self {
            paragraph: node
                .child("pPr")
                .map(|node| theme.paragraph(node))
                .unwrap_or_default(),
            characters: node
                .child("rPr")
                .map(|node| theme.characters(node))
                .unwrap_or_default(),
            fill: cell.and_then(|node| theme.shading(node)),
            borders,
            padding: cell_padding(table.and_then(|node| node.child("tblCellMar"))),
        }
    }

    pub(super) fn overlay(&mut self, over: &Self) {
        self.paragraph.overlay(&over.paragraph);
        self.characters.overlay(&over.characters);
        if over.fill.is_some() {
            self.fill = over.fill;
        }
        for (border, over) in self.borders.iter_mut().zip(&over.borders) {
            overlay_border(border, over);
        }
        for (padding, over) in self.padding.iter_mut().zip(&over.padding) {
            *padding = over.or(*padding);
        }
    }
}

/// A table style: the whole table first, then its conditional parts by name.
#[derive(Clone, Default)]
pub(super) struct TableStyle {
    pub(super) whole: TablePart,
    pub(super) parts: BTreeMap<String, TablePart>,
}

pub(super) struct Styles<'a> {
    theme: WordTheme<'a>,
    nodes: BTreeMap<String, XmlNode<'a>>,
    default_paragraph: Option<String>,
    default_table: Option<String>,
    pub(super) defaults: ResolvedStyle,
    resolved: RefCell<BTreeMap<String, Rc<ResolvedStyle>>>,
    tables: RefCell<BTreeMap<String, Rc<TableStyle>>>,
}

impl<'a> Styles<'a> {
    pub(super) fn parse(root: Option<XmlNode<'a>>, theme: WordTheme<'a>) -> Self {
        let mut styles = Self {
            theme,
            nodes: BTreeMap::new(),
            default_paragraph: None,
            default_table: None,
            defaults: ResolvedStyle::default(),
            resolved: RefCell::default(),
            tables: RefCell::default(),
        };
        for node in root.into_iter().flat_map(XmlNode::children) {
            if node.is("docDefaults") {
                if let Some(node) = node.path(&["pPrDefault", "pPr"]) {
                    styles.defaults.paragraph = theme.paragraph(node);
                }
                if let Some(node) = node.path(&["rPrDefault", "rPr"]) {
                    styles.defaults.characters = theme.characters(node);
                }
                continue;
            }
            let Some(id) = node.attr("styleId").filter(|_| node.is("style")) else {
                continue;
            };
            let is_default = node.flag("default") == Some(true);
            match node.attr("type").as_deref() {
                Some("paragraph") if is_default => {
                    styles.default_paragraph = Some(id.to_string());
                }
                Some("table") if is_default => styles.default_table = Some(id.to_string()),
                _ => {}
            }
            styles.nodes.insert(id.into_owned(), node);
        }
        styles.defaults.characters.size.get_or_insert(10.0);
        styles
    }

    /// The style and everything it is based on, from the base up.
    fn chain(&self, id: &str) -> Vec<XmlNode<'a>> {
        let mut chain = Vec::new();
        let mut next = Some(id.to_string());
        while let Some(node) = next.and_then(|id| self.nodes.get(&id)) {
            if chain.len() >= MAX_STYLE_DEPTH {
                break;
            }
            chain.push(*node);
            next = value_of(*node, "basedOn");
        }
        chain.reverse();
        chain
    }

    pub(super) fn paragraph_style_id(&self, id: Option<&str>) -> Option<String> {
        id.filter(|id| self.nodes.contains_key(*id))
            .map(str::to_string)
            .or_else(|| self.default_paragraph.clone())
    }

    /// A paragraph or character style without the document defaults.
    pub(super) fn resolve(&self, id: &str, numbering: &Numbering<'_>) -> Rc<ResolvedStyle> {
        if let Some(style) = self.resolved.borrow().get(id) {
            return Rc::clone(style);
        }
        let mut style = ResolvedStyle::default();
        for node in self.chain(id) {
            if let Some(node) = node.child("pPr") {
                let mut own = self.theme.paragraph(node);
                if let Some(number_id) = own.number_id {
                    // A list the style brings along sets the indents the style leaves open.
                    let level = own
                        .number_level
                        .or_else(|| numbering.level_for_style(number_id, id))
                        .unwrap_or(0);
                    own.number_level = Some(level);
                    if let Some(node) = numbering.paragraph(number_id, level) {
                        style.paragraph.overlay(&self.theme.paragraph(node));
                    }
                }
                style.paragraph.overlay(&own);
            }
            if let Some(node) = node.child("rPr") {
                style.characters.overlay(&self.theme.characters(node));
            }
        }
        let style = Rc::new(style);
        self.resolved
            .borrow_mut()
            .insert(id.to_string(), Rc::clone(&style));
        style
    }

    /// The list a style belongs to, for lists that are only named by their style.
    pub(super) fn number_id(&self, id: &str) -> Option<u32> {
        self.chain(id)
            .into_iter()
            .rev()
            .find_map(|node| node.path(&["pPr", "numPr", "numId"])?.number("val"))
            .map(|value| value.max(0.0) as u32)
    }

    pub(super) fn table(&self, id: Option<&str>) -> Rc<TableStyle> {
        let id = id
            .filter(|id| self.nodes.contains_key(*id))
            .map(str::to_string)
            .or_else(|| self.default_table.clone())
            .unwrap_or_default();
        if let Some(style) = self.tables.borrow().get(&id) {
            return Rc::clone(style);
        }
        let mut style = TableStyle::default();
        for node in self.chain(&id) {
            style.whole.overlay(&TablePart::parse(node, self.theme));
            for part in node.children().filter(|child| child.is("tblStylePr")) {
                if let Some(kind) = part.attr("type") {
                    style
                        .parts
                        .entry(kind.into_owned())
                        .or_default()
                        .overlay(&TablePart::parse(part, self.theme));
                }
            }
        }
        let style = Rc::new(style);
        self.tables.borrow_mut().insert(id, Rc::clone(&style));
        style
    }
}

/// The theme's script tag for the document's East Asian language.
pub(super) fn east_asian_script(settings: Option<XmlNode<'_>>) -> &'static str {
    let language = settings
        .and_then(|node| node.child("themeFontLang"))
        .and_then(|node| node.attr("eastAsia"))
        .unwrap_or_default()
        .to_ascii_lowercase();
    if language.starts_with("ja") {
        "Jpan"
    } else if language.starts_with("ko") {
        "Hang"
    } else if matches!(language.as_str(), "zh-tw" | "zh-hk" | "zh-mo") {
        "Hant"
    } else {
        "Hans"
    }
}
