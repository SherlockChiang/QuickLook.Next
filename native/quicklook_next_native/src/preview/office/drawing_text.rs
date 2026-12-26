//! DrawingML text: list styles, their inheritance, and paragraphs with resolved formatting.
use super::super::types::{OfficeBlockDto, OfficeParagraphDto, OfficeRunDto};
use super::super::OFFICE_EMUS_PER_DIP;
use super::geometry::round;
use super::package::Package;
use super::theme::{font_line_factor, is_east_asian, safe_font_name, Color, Fill, Palette};
use super::xml::XmlNode;

#[cfg(test)]
mod tests;

pub(super) const DIPS_PER_POINT: f64 = 96.0 / 72.0;
const MAX_PARAGRAPHS: usize = 600;
const MAX_RUN_CHARS: usize = 20_000;

#[derive(Clone, Debug, Default)]
pub(super) struct CharacterStyle {
    /// Points.
    pub(super) size: Option<f64>,
    pub(super) bold: Option<bool>,
    pub(super) italic: Option<bool>,
    pub(super) underline: Option<bool>,
    pub(super) strike: Option<bool>,
    pub(super) capitals: Option<bool>,
    pub(super) small_capitals: Option<bool>,
    pub(super) color: Option<Color>,
    pub(super) highlight: Option<Color>,
    pub(super) latin: Option<String>,
    pub(super) east_asian: Option<String>,
    /// Above zero for superscript, below for subscript.
    pub(super) baseline: Option<f64>,
}

impl CharacterStyle {
    pub(super) fn overlay(&mut self, over: &Self) {
        fn set<T: Clone>(target: &mut Option<T>, value: &Option<T>) {
            if value.is_some() {
                target.clone_from(value);
            }
        }
        set(&mut self.size, &over.size);
        set(&mut self.bold, &over.bold);
        set(&mut self.italic, &over.italic);
        set(&mut self.underline, &over.underline);
        set(&mut self.strike, &over.strike);
        set(&mut self.capitals, &over.capitals);
        set(&mut self.small_capitals, &over.small_capitals);
        set(&mut self.color, &over.color);
        set(&mut self.highlight, &over.highlight);
        set(&mut self.latin, &over.latin);
        set(&mut self.east_asian, &over.east_asian);
        set(&mut self.baseline, &over.baseline);
    }

    pub(super) fn parse(node: XmlNode<'_>, palette: Palette<'_>) -> Self {
        let font = |name: &str| {
            node.child(name)
                .and_then(|font| font.attr("typeface"))
                .and_then(|name| {
                    if name.starts_with('+') {
                        // The script only matters when the theme leaves its East Asian font open.
                        palette.theme.font(&name, "Hans")
                    } else {
                        safe_font_name(&name)
                    }
                })
        };
        Self {
            size: node
                .number("sz")
                .map(|size| (size / 100.0).clamp(1.0, 400.0)),
            bold: node.flag("b"),
            italic: node.flag("i"),
            underline: node.attr("u").map(|value| value != "none"),
            strike: node.attr("strike").map(|value| value != "noStrike"),
            capitals: node.attr("cap").map(|value| value == "all"),
            small_capitals: node.attr("cap").map(|value| value == "small"),
            color: palette.fill_in(node).as_ref().and_then(Fill::average),
            highlight: node
                .child("highlight")
                .and_then(|highlight| palette.color_in(highlight)),
            latin: font("latin"),
            east_asian: font("ea"),
            baseline: node.number("baseline").map(|value| value / 100_000.0),
        }
    }

    /// Families to try in order. East Asian text falls through a Latin font to its own.
    pub(super) fn font_for(&self, text: &str) -> Option<String> {
        let wants_east_asian = text.chars().any(is_east_asian);
        match (&self.latin, &self.east_asian) {
            (Some(latin), Some(east_asian)) if wants_east_asian && latin != east_asian => {
                Some(format!("{latin}, {east_asian}"))
            }
            (None, Some(east_asian)) if wants_east_asian => Some(east_asian.clone()),
            (latin, _) => latin.clone(),
        }
    }

    /// Runs of `text`. Small capitals need a smaller size for their lowercase letters only.
    pub(super) fn runs(&self, text: &str, scale: f64) -> Vec<OfficeRunDto> {
        if self.small_capitals != Some(true) || self.capitals == Some(true) {
            return vec![self.run(text, scale)];
        }
        let mut parts: Vec<(bool, String)> = Vec::new();
        for ch in text.chars() {
            let is_small = ch.is_lowercase();
            match parts.last_mut() {
                Some((last, part)) if *last == is_small => part.push(ch),
                _ => parts.push((is_small, ch.to_string())),
            }
        }
        parts
            .iter()
            .map(|(_, part)| self.run(part, scale))
            .collect()
    }

    /// A run of `text`, with superscripts as real characters where Unicode has them.
    pub(super) fn run(&self, text: &str, scale: f64) -> OfficeRunDto {
        let mut size = self.size.unwrap_or(18.0) * scale * DIPS_PER_POINT;
        let mut text = if self.capitals == Some(true) || self.small_capitals == Some(true) {
            if self.capitals != Some(true) && text.chars().any(char::is_lowercase) {
                size *= 0.8;
            }
            text.to_uppercase()
        } else {
            text.to_string()
        };
        if let Some(baseline) = self.baseline.filter(|value| value.abs() > 0.01) {
            match shifted_characters(&text, baseline > 0.0) {
                Some(shifted) => text = shifted,
                None => size *= 0.66,
            }
        }
        OfficeRunDto {
            font: self.font_for(&text),
            font_size: round(size),
            color: self.color.map(Color::hex),
            highlight: self.highlight.map(Color::hex),
            bold: self.bold == Some(true),
            italic: self.italic == Some(true),
            underline: self.underline == Some(true),
            strike: self.strike == Some(true),
            text,
        }
    }
}

fn shifted_characters(text: &str, up: bool) -> Option<String> {
    const DIGITS_UP: [char; 10] = ['⁰', '¹', '²', '³', '⁴', '⁵', '⁶', '⁷', '⁸', '⁹'];
    text.chars()
        .map(|ch| match ch {
            '0'..='9' if up => Some(DIGITS_UP[(ch as u8 - b'0') as usize]),
            '0'..='9' => char::from_u32(0x2080 + u32::from(ch as u8 - b'0')),
            '+' => Some(if up { '⁺' } else { '₊' }),
            '-' | '−' => Some(if up { '⁻' } else { '₋' }),
            '(' => Some(if up { '⁽' } else { '₍' }),
            ')' => Some(if up { '⁾' } else { '₎' }),
            'n' if up => Some('ⁿ'),
            'i' if up => Some('ⁱ'),
            _ => None,
        })
        .collect()
}

/// About how wide `text` is at this size, without asking for the font.
pub(super) fn text_width(text: &str, size: f64) -> f64 {
    let ems: f64 = text
        .chars()
        .map(|ch| match ch {
            '\n' => 0.0,
            ' ' | 'i' | 'j' | 'l' | 'I' | '.' | ',' | ';' | ':' | '\'' | '|' | '!' => 0.26,
            'f' | 't' | 'r' | '(' | ')' | '[' | ']' | '/' | '-' | '"' => 0.34,
            'm' | 'w' | 'M' | 'W' | '@' | '%' => 0.84,
            '\u{2003}' => 1.0,
            '\u{2009}' => 0.2,
            'A'..='Z' => 0.64,
            _ if is_east_asian(ch) => 1.0,
            _ => 0.5,
        })
        .sum();
    ems * size
}

/// Joins neighbouring runs that look the same; Office splits text for editing history alone.
pub(super) fn push_run(runs: &mut Vec<OfficeRunDto>, run: OfficeRunDto) {
    if run.text.is_empty() {
        return;
    }
    if let Some(last) = runs.last_mut() {
        let same = last.font_size == run.font_size
            && last.font == run.font
            && last.color == run.color
            && last.highlight == run.highlight
            && last.bold == run.bold
            && last.italic == run.italic
            && last.underline == run.underline
            && last.strike == run.strike;
        if same {
            last.text.push_str(&run.text);
            return;
        }
    }
    runs.push(run);
}

#[derive(Clone, Copy, Debug)]
enum Spacing {
    /// A share of the line height.
    Share(f64),
    Dips(f64),
}

impl Spacing {
    fn parse(node: XmlNode<'_>) -> Option<Self> {
        if let Some(share) = node.child("spcPct").and_then(|value| value.attr("val")) {
            let value = match share.strip_suffix('%') {
                Some(value) => value.parse::<f64>().ok()? / 100.0,
                None => share.parse::<f64>().ok()? / 100_000.0,
            };
            return value.is_finite().then_some(Self::Share(value));
        }
        let points = node.child("spcPts")?.number("val")? / 100.0;
        Some(Self::Dips(points * DIPS_PER_POINT))
    }
}

#[derive(Clone, Debug)]
enum Bullet {
    None,
    Character(String),
    Number { kind: String, start: u32 },
}

#[derive(Clone, Debug, Default)]
pub(super) struct ParagraphStyle {
    alignment: Option<&'static str>,
    left: Option<f64>,
    first_line: Option<f64>,
    before: Option<Spacing>,
    after: Option<Spacing>,
    line: Option<Spacing>,
    bullet: Option<Bullet>,
    bullet_font: Option<String>,
    bullet_color: Option<Color>,
    bullet_size: Option<f64>,
    pub(super) characters: CharacterStyle,
}

impl ParagraphStyle {
    fn overlay(&mut self, over: &Self) {
        macro_rules! set {
            ($($field:ident),+) => {
                $(if over.$field.is_some() { self.$field.clone_from(&over.$field); })+
            };
        }
        set!(
            alignment,
            left,
            first_line,
            before,
            after,
            line,
            bullet,
            bullet_font,
            bullet_color,
            bullet_size
        );
        self.characters.overlay(&over.characters);
    }

    fn parse(node: XmlNode<'_>, palette: Palette<'_>) -> Self {
        let dips = |name| node.number(name).map(|value| value / OFFICE_EMUS_PER_DIP);
        let spacing = |name| node.child(name).and_then(Spacing::parse);
        let mut style = Self {
            alignment: node.attr("algn").map(|value| match value.as_ref() {
                "ctr" => "center",
                "r" => "right",
                "just" | "dist" | "justLow" | "thaiDist" => "justify",
                _ => "left",
            }),
            left: dips("marL"),
            first_line: dips("indent"),
            before: spacing("spcBef"),
            after: spacing("spcAft"),
            line: spacing("lnSpc"),
            characters: node
                .child("defRPr")
                .map(|node| CharacterStyle::parse(node, palette))
                .unwrap_or_default(),
            ..Self::default()
        };
        for child in node.children() {
            match child.name() {
                "buNone" => style.bullet = Some(Bullet::None),
                "buChar" => {
                    // SmartArt drawings write the character twice; Office shows it once.
                    style.bullet = child
                        .attr("char")
                        .map(|value| Bullet::Character(value.chars().take(1).collect()));
                }
                "buBlip" => style.bullet = Some(Bullet::Character("•".to_string())),
                "buAutoNum" => {
                    style.bullet = Some(Bullet::Number {
                        kind: child.attr("type").unwrap_or_default().into_owned(),
                        start: child.number("startAt").unwrap_or(1.0).clamp(1.0, 32_767.0) as u32,
                    });
                }
                "buFont" => {
                    style.bullet_font = child
                        .attr("typeface")
                        .and_then(|name| safe_font_name(&name));
                }
                "buClr" => style.bullet_color = palette.color_in(child),
                "buSzPct" => {
                    style.bullet_size = child
                        .number("val")
                        .map(|value| (value / 100_000.0).clamp(0.25, 4.0));
                }
                _ => {}
            }
        }
        style
    }
}

/// Paragraph styles for the nine outline levels.
#[derive(Clone, Debug, Default)]
pub(super) struct ListStyle(pub(super) [ParagraphStyle; 9]);

impl ListStyle {
    pub(super) fn parse(node: XmlNode<'_>, palette: Palette<'_>) -> Self {
        let mut style = Self::default();
        if let Some(default) = node.child("defPPr") {
            let default = ParagraphStyle::parse(default, palette);
            for level in &mut style.0 {
                level.overlay(&default);
            }
        }
        for child in node.children() {
            let level = child
                .name()
                .strip_prefix("lvl")
                .and_then(|name| name.strip_suffix("pPr"))
                .and_then(|level| level.parse::<usize>().ok())
                .filter(|level| (1..=9).contains(level));
            if let Some(level) = level {
                style.0[level - 1].overlay(&ParagraphStyle::parse(child, palette));
            }
        }
        style
    }

    pub(super) fn overlay(&mut self, over: &Self) {
        for (level, over) in self.0.iter_mut().zip(&over.0) {
            level.overlay(over);
        }
    }

    pub(super) fn overlay_characters(&mut self, over: &CharacterStyle) {
        for level in &mut self.0 {
            level.characters.overlay(over);
        }
    }
}

#[derive(Clone, Copy)]
pub(super) struct TextOptions {
    pub(super) font_scale: f64,
    pub(super) line_reduction: f64,
    /// What a slide-number field shows.
    pub(super) slide_number: Option<usize>,
}

impl Default for TextOptions {
    fn default() -> Self {
        Self {
            font_scale: 1.0,
            line_reduction: 0.0,
            slide_number: None,
        }
    }
}

/// The paragraphs of a text body, or nothing when it holds no text at all.
pub(super) fn text_blocks(
    package: &Package,
    body: XmlNode<'_>,
    styles: &ListStyle,
    palette: Palette<'_>,
    options: TextOptions,
) -> Vec<OfficeBlockDto> {
    let mut blocks = Vec::new();
    let mut has_text = false;
    let mut counters: [Option<(String, u32)>; 9] = Default::default();
    for paragraph in body
        .children()
        .filter(|child| child.is("p"))
        .take(MAX_PARAGRAPHS)
    {
        let properties = paragraph.child("pPr");
        let level = properties
            .and_then(|node| node.number("lvl"))
            .map_or(0, |level| (level.max(0.0) as usize).min(8));
        let mut style = styles.0[level].clone();
        if let Some(properties) = properties {
            style.overlay(&ParagraphStyle::parse(properties, palette));
        }

        let mut runs = Vec::new();
        for child in paragraph.children() {
            let text = match child.name() {
                "r" => child.child("t").map(XmlNode::text).unwrap_or_default(),
                "br" => "\n".to_string(),
                "fld" => match (child.attr("type").as_deref(), options.slide_number) {
                    (Some("slidenum"), Some(number)) => number.to_string(),
                    _ => child.child("t").map(XmlNode::text).unwrap_or_default(),
                },
                "m" | "oMath" | "oMathPara" => math_text(child),
                _ => continue,
            };
            if text.is_empty() || !package.take_element() {
                continue;
            }
            let mut characters = style.characters.clone();
            if let Some(properties) = child.child("rPr") {
                characters.overlay(&CharacterStyle::parse(properties, palette));
                if properties.child("hlinkClick").is_some() {
                    characters.underline = Some(true);
                    characters.color = palette.scheme("hlink").or(characters.color);
                }
            }
            let text: String = text.chars().take(MAX_RUN_CHARS).collect();
            for run in characters.runs(&text, options.font_scale) {
                push_run(&mut runs, run);
            }
        }

        let is_empty = runs.iter().all(|run| run.text.trim().is_empty());
        has_text |= !is_empty;
        if runs.is_empty() {
            let mut characters = style.characters.clone();
            if let Some(properties) = paragraph.child("endParaRPr") {
                characters.overlay(&CharacterStyle::parse(properties, palette));
            }
            runs.push(characters.run(" ", options.font_scale));
        }
        let bullet = if is_empty {
            None
        } else {
            paragraph_bullet(&style, level, &mut counters, &runs[0])
        };
        blocks.push(OfficeBlockDto {
            paragraph: Some(Box::new(finish_paragraph(
                &style,
                runs,
                bullet,
                options.line_reduction,
                blocks.is_empty(),
            ))),
            ..OfficeBlockDto::default()
        });
    }
    if !has_text {
        return Vec::new();
    }
    // Space below the last paragraph would push centred text off its middle.
    if let Some(last) = blocks.last_mut().and_then(|block| block.paragraph.as_mut()) {
        last.space_after = 0.0;
    }
    blocks
}

/// Linear text of an equation.
pub(super) fn math_text(node: XmlNode<'_>) -> String {
    node.children()
        .map(|child| {
            if child.is("t") {
                child.text()
            } else {
                math_text(child)
            }
        })
        .collect()
}

fn finish_paragraph(
    style: &ParagraphStyle,
    runs: Vec<OfficeRunDto>,
    bullet: Option<OfficeRunDto>,
    line_reduction: f64,
    is_first: bool,
) -> OfficeParagraphDto {
    let tallest = runs
        .iter()
        .max_by(|left, right| left.font_size.total_cmp(&right.font_size));
    let size = tallest.map_or(24.0, |run| run.font_size);
    let natural = size * font_line_factor(tallest.and_then(|run| run.font.as_deref()));
    let gap = |spacing: Option<Spacing>| match spacing {
        Some(Spacing::Share(share)) => (share * natural).max(0.0),
        Some(Spacing::Dips(dips)) => dips.max(0.0),
        None => 0.0,
    };
    let (line_height, line_height_exact) = match style.line {
        Some(Spacing::Dips(dips)) => (dips, true),
        Some(Spacing::Share(share)) => {
            let share = (share - line_reduction).max(0.5);
            if (share - 1.0).abs() < 0.01 {
                (0.0, false)
            } else {
                (natural * share, share < 1.0)
            }
        }
        None if line_reduction > 0.0 => (natural * (1.0 - line_reduction).max(0.5), true),
        None => (0.0, false),
    };
    OfficeParagraphDto {
        runs,
        first_line: round(match &bullet {
            // Without room for the marker the text would start on top of it.
            Some(marker) => style.first_line.unwrap_or(0.0).min(-marker.font_size * 0.6),
            None => style.first_line.unwrap_or(0.0),
        }),
        left: round(style.left.unwrap_or(0.0).max(0.0)),
        bullet,
        alignment: style.alignment.filter(|value| *value != "left"),
        // PowerPoint drops the space above the first paragraph of a box.
        space_before: if is_first {
            0.0
        } else {
            round(gap(style.before))
        },
        space_after: round(gap(style.after)),
        line_height: round(line_height),
        line_height_exact,
        ..OfficeParagraphDto::default()
    }
}

fn paragraph_bullet(
    style: &ParagraphStyle,
    level: usize,
    counters: &mut [Option<(String, u32)>; 9],
    first_run: &OfficeRunDto,
) -> Option<OfficeRunDto> {
    for counter in &mut counters[level + 1..] {
        *counter = None;
    }
    let text = match style.bullet.as_ref() {
        Some(Bullet::Character(value)) => {
            counters[level] = None;
            symbol_text(value, style.bullet_font.as_deref())
        }
        Some(Bullet::Number { kind, start }) => {
            let next = match &counters[level] {
                Some((last_kind, value)) if last_kind == kind => value.saturating_add(1),
                _ => *start,
            };
            counters[level] = Some((kind.clone(), next));
            numbered_marker(kind, next)
        }
        Some(Bullet::None) | None => {
            counters[level] = None;
            return None;
        }
    };
    if text.trim().is_empty() {
        return None;
    }
    Some(OfficeRunDto {
        text,
        font_size: round(first_run.font_size * style.bullet_size.unwrap_or(1.0)),
        font: first_run.font.clone(),
        color: style
            .bullet_color
            .map(Color::hex)
            .or_else(|| first_run.color.clone()),
        bold: matches!(style.bullet, Some(Bullet::Number { .. })) && first_run.bold,
        ..OfficeRunDto::default()
    })
}

fn numbered_marker(kind: &str, value: u32) -> String {
    let number = if kind.starts_with("alphaLc") {
        format_number(value, "lowerLetter")
    } else if kind.starts_with("alphaUc") {
        format_number(value, "upperLetter")
    } else if kind.starts_with("romanLc") {
        format_number(value, "lowerRoman")
    } else if kind.starts_with("romanUc") {
        format_number(value, "upperRoman")
    } else if kind.starts_with("circleNum") {
        format_number(value, "decimalEnclosedCircle")
    } else if kind.starts_with("ea1Ch") {
        format_number(value, "chineseCounting")
    } else {
        value.to_string()
    };
    if kind.ends_with("ParenBoth") {
        format!("({number})")
    } else if kind.ends_with("ParenR") {
        format!("{number})")
    } else if kind.ends_with("Period") {
        format!("{number}.")
    } else {
        number
    }
}

/// Formats a list number the way Word's `numFmt` names it.
pub(super) fn format_number(value: u32, format: &str) -> String {
    match format {
        "lowerLetter" | "upperLetter" => {
            let first = if format == "lowerLetter" { b'a' } else { b'A' };
            let index = value.saturating_sub(1);
            let letter = char::from(first + (index % 26) as u8);
            letter.to_string().repeat((index / 26 + 1).min(8) as usize)
        }
        "lowerRoman" => roman(value).to_lowercase(),
        "upperRoman" => roman(value),
        "decimalZero" => format!("{value:02}"),
        "none" => String::new(),
        "decimalEnclosedCircle" | "decimalEnclosedCircleChinese" if (1..=20).contains(&value) => {
            char::from_u32(0x245F + value)
                .map(|ch| ch.to_string())
                .unwrap_or_default()
        }
        "chineseCounting"
        | "chineseCountingThousand"
        | "taiwaneseCounting"
        | "taiwaneseCountingThousand"
        | "japaneseCounting"
        | "ideographDigital" => chinese_number(value),
        "ideographTraditional" => cycle("甲乙丙丁戊己庚辛壬癸", value),
        "ideographZodiac" => cycle("子丑寅卯辰巳午未申酉戌亥", value),
        _ => value.to_string(),
    }
}

fn cycle(characters: &str, value: u32) -> String {
    let count = characters.chars().count();
    characters
        .chars()
        .nth((value.saturating_sub(1) as usize) % count.max(1))
        .map(|ch| ch.to_string())
        .unwrap_or_default()
}

fn roman(value: u32) -> String {
    if value == 0 || value > 3_999 {
        return value.to_string();
    }
    const PARTS: [(u32, &str); 13] = [
        (1000, "M"),
        (900, "CM"),
        (500, "D"),
        (400, "CD"),
        (100, "C"),
        (90, "XC"),
        (50, "L"),
        (40, "XL"),
        (10, "X"),
        (9, "IX"),
        (5, "V"),
        (4, "IV"),
        (1, "I"),
    ];
    let mut left = value;
    let mut out = String::new();
    for (size, text) in PARTS {
        while left >= size {
            out.push_str(text);
            left -= size;
        }
    }
    out
}

fn chinese_number(value: u32) -> String {
    const DIGITS: [&str; 10] = ["零", "一", "二", "三", "四", "五", "六", "七", "八", "九"];
    let digit = |value: u32| DIGITS[(value % 10) as usize];
    match value {
        0..=9 => digit(value).to_string(),
        10..=19 => format!("十{}", if value == 10 { "" } else { digit(value) }),
        20..=99 => format!(
            "{}十{}",
            digit(value / 10),
            if value.is_multiple_of(10) {
                ""
            } else {
                digit(value)
            }
        ),
        100..=999 => {
            let rest = value % 100;
            let tail = match rest {
                0 => String::new(),
                1..=9 => format!("零{}", digit(rest)),
                10..=19 => format!("一{}", chinese_number(rest)),
                _ => chinese_number(rest),
            };
            format!("{}百{tail}", digit(value / 100))
        }
        _ => value.to_string(),
    }
}

/// Bullets from symbol fonts as ordinary characters, so they survive without that font.
pub(super) fn symbol_text(value: &str, font: Option<&str>) -> String {
    let font = font.unwrap_or("").to_ascii_lowercase();
    let is_wingdings = font.contains("wingdings") || font.contains("webdings");
    let is_symbol = font.contains("symbol");
    // The numbered variants have other characters in the same places.
    let variant = font.chars().last().filter(|_| is_wingdings);
    value
        .chars()
        .map(|ch| {
            let code = u32::from(ch);
            let private = (0xF000..=0xF0FF).contains(&code);
            if !(is_wingdings || is_symbol || private) {
                return ch;
            }
            match (variant, code & 0xFF) {
                (Some('2'), 0x4F | 0xCD | 0xD0) => return '✗',
                (Some('2'), 0x50) => return '✓',
                (Some('2'), 0x52) => return '☑',
                (Some('2'), 0x95 | 0x96) => return '•',
                (Some('2'), 0x97 | 0x98) => return '●',
                (Some('2'), 0x99..=0x9C) => return '○',
                (Some('2'), 0x9D..=0xA0) => return '▪',
                (Some('2'), 0xA1 | 0xA2) => return '■',
                (Some('2'), 0xA3..=0xA9) => return '□',
                (Some('2'), _) => return '•',
                (Some('3'), 0x70 | 0x78 | 0x7B) => return '▲',
                (Some('3'), 0x71 | 0x79 | 0x7C) => return '▼',
                (Some('3'), 0x74 | 0x7E) => return '◀',
                (Some('3'), _) => return '▶',
                _ => {}
            }
            match (code & 0xFF, is_wingdings || (private && !is_symbol)) {
                (0x6C, true) => '●',
                (0x6E, true) => '■',
                (0x6F | 0x71 | 0x72 | 0xA8, true) => '□',
                (0x75, true) => '◆',
                (0x76, true) => '❖',
                (0x77, true) => '◆',
                (0xA1, true) => '○',
                (0xA7, true) => '▪',
                (0xB7, true) => '•',
                (0xD8, true) => '➢',
                (0xE0 | 0xE8, true) => '→',
                (0xFB, true) => '✗',
                (0xFC, true) => '✓',
                (0xFE, true) => '☑',
                (0xB7, false) => '•',
                (0xA8, false) => '♦',
                (0xAE, false) => '→',
                (0x2D, false) => '−',
                _ if private => '•',
                _ if is_wingdings => '▪',
                _ => ch,
            }
        })
        .collect()
}
