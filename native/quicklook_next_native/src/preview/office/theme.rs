//! DrawingML theme colours, fonts, fills and lines shared by presentations and documents.
use std::collections::BTreeMap;

use super::super::types::{OfficeGradientDto, OfficeGradientStopDto};
use super::super::OFFICE_EMUS_PER_DIP;
use super::xml::XmlNode;

#[cfg(test)]
mod tests;

const MAX_GRADIENT_STOPS: usize = 16;
const MAX_FONT_NAME_CHARS: usize = 64;

/// sRGB components and opacity, each from 0 to 1.
#[derive(Clone, Copy, Debug, PartialEq)]
pub(super) struct Color {
    pub(super) r: f64,
    pub(super) g: f64,
    pub(super) b: f64,
    pub(super) a: f64,
}

impl Color {
    pub(super) const BLACK: Self = Self::rgb(0, 0, 0);
    pub(super) const WHITE: Self = Self::rgb(255, 255, 255);

    pub(super) const fn rgb(r: u8, g: u8, b: u8) -> Self {
        Self {
            r: r as f64 / 255.0,
            g: g as f64 / 255.0,
            b: b as f64 / 255.0,
            a: 1.0,
        }
    }

    pub(super) fn from_hex(value: &str) -> Option<Self> {
        let hex = value.trim().trim_start_matches('#');
        if hex.len() != 6 || !hex.bytes().all(|byte| byte.is_ascii_hexdigit()) {
            return None;
        }
        let packed = u32::from_str_radix(hex, 16).ok()?;
        Some(Self::rgb(
            (packed >> 16) as u8,
            (packed >> 8) as u8,
            packed as u8,
        ))
    }

    /// `#RRGGBB`, or `#AARRGGBB` when the colour is not opaque.
    pub(super) fn hex(self) -> String {
        let byte = |value: f64| (value.clamp(0.0, 1.0) * 255.0).round() as u8;
        let (r, g, b, a) = (byte(self.r), byte(self.g), byte(self.b), byte(self.a));
        if a == 255 {
            format!("#{r:02X}{g:02X}{b:02X}")
        } else {
            format!("#{a:02X}{r:02X}{g:02X}{b:02X}")
        }
    }

    pub(super) fn mix(self, other: Self, amount: f64) -> Self {
        let lerp = |from: f64, to: f64| from + (to - from) * amount;
        Self {
            r: lerp(self.r, other.r),
            g: lerp(self.g, other.g),
            b: lerp(self.b, other.b),
            a: self.a,
        }
    }

    pub(super) fn is_dark(self) -> bool {
        self.r * 0.299 + self.g * 0.587 + self.b * 0.114 < 0.5
    }

    fn map_linear(self, map: impl Fn(f64) -> f64) -> Self {
        let apply = |value: f64| to_srgb(map(to_linear(value)).clamp(0.0, 1.0));
        Self {
            r: apply(self.r),
            g: apply(self.g),
            b: apply(self.b),
            a: self.a,
        }
    }

    fn map_hsl(self, map: impl Fn(f64, f64, f64) -> (f64, f64, f64)) -> Self {
        let (h, s, l) = to_hsl(self);
        let (h, s, l) = map(h, s, l);
        from_hsl(h, s.clamp(0.0, 1.0), l.clamp(0.0, 1.0), self.a)
    }
}

fn to_linear(value: f64) -> f64 {
    if value <= 0.04045 {
        value / 12.92
    } else {
        ((value + 0.055) / 1.055).powf(2.4)
    }
}

fn to_srgb(value: f64) -> f64 {
    if value <= 0.003_130_8 {
        value * 12.92
    } else {
        1.055 * value.powf(1.0 / 2.4) - 0.055
    }
}

fn to_hsl(color: Color) -> (f64, f64, f64) {
    let max = color.r.max(color.g).max(color.b);
    let min = color.r.min(color.g).min(color.b);
    let l = (max + min) / 2.0;
    let delta = max - min;
    if delta <= f64::EPSILON {
        return (0.0, 0.0, l);
    }
    let s = if l > 0.5 {
        delta / (2.0 - max - min)
    } else {
        delta / (max + min)
    };
    let h = if max == color.r {
        (color.g - color.b) / delta + if color.g < color.b { 6.0 } else { 0.0 }
    } else if max == color.g {
        (color.b - color.r) / delta + 2.0
    } else {
        (color.r - color.g) / delta + 4.0
    };
    (h / 6.0, s, l)
}

fn from_hsl(h: f64, s: f64, l: f64, a: f64) -> Color {
    if s <= 0.0 {
        return Color {
            r: l,
            g: l,
            b: l,
            a,
        };
    }
    let q = if l < 0.5 {
        l * (1.0 + s)
    } else {
        l + s - l * s
    };
    let p = 2.0 * l - q;
    let channel = |t: f64| {
        let t = t.rem_euclid(1.0);
        if t < 1.0 / 6.0 {
            p + (q - p) * 6.0 * t
        } else if t < 0.5 {
            q
        } else if t < 2.0 / 3.0 {
            p + (q - p) * (2.0 / 3.0 - t) * 6.0
        } else {
            p
        }
    };
    Color {
        r: channel(h + 1.0 / 3.0),
        g: channel(h),
        b: channel(h - 1.0 / 3.0),
        a,
    }
}

/// Keeps document-supplied font names to plain family names, never a URI, path or font file.
pub(super) fn safe_font_name(name: &str) -> Option<String> {
    let name = name.trim().trim_start_matches('@');
    let valid = !name.is_empty()
        && !name.starts_with('+')
        && name.chars().count() <= MAX_FONT_NAME_CHARS
        && name.chars().all(|ch| {
            ch.is_alphanumeric() || matches!(ch, ' ' | '-' | '_' | '.' | '&' | '(' | ')')
        });
    valid.then(|| name.to_string())
}

pub(super) fn is_east_asian(ch: char) -> bool {
    matches!(u32::from(ch),
        0x1100..=0x11FF | 0x2E80..=0x9FFF | 0xAC00..=0xD7AF | 0xF900..=0xFAFF
        | 0xFE30..=0xFE4F | 0xFF00..=0xFFEF | 0x20000..=0x3FFFF)
}

/// Line height of common Office fonts as a multiple of the font size.
pub(super) fn font_line_factor(font: Option<&str>) -> f64 {
    let first = font.unwrap_or("").split(',').next().unwrap_or("");
    match first.trim().to_ascii_lowercase().as_str() {
        "times new roman" | "arial" | "helvetica" | "georgia" => 1.15,
        "simsun" | "宋体" | "simhei" | "黑体" | "fangsong" | "仿宋" | "kaiti" | "楷体" => {
            1.14
        }
        "microsoft yahei" | "微软雅黑" | "segoe ui" => 1.32,
        "aptos" | "aptos display" => 1.28,
        "等线" | "dengxian" => 1.2,
        _ => 1.21,
    }
}

#[derive(Default)]
struct ThemeFonts {
    latin: Option<String>,
    east_asian: Option<String>,
    scripts: BTreeMap<String, String>,
}

impl ThemeFonts {
    fn parse(node: Option<XmlNode<'_>>) -> Self {
        let typeface = |name: &str| {
            node.and_then(|node| node.child(name))
                .and_then(|font| font.attr("typeface"))
                .and_then(|name| safe_font_name(&name))
        };
        Self {
            latin: typeface("latin"),
            east_asian: typeface("ea"),
            scripts: node
                .into_iter()
                .flat_map(XmlNode::children)
                .filter(|child| child.is("font"))
                .filter_map(|font| {
                    Some((
                        font.attr("script")?.into_owned(),
                        safe_font_name(&font.attr("typeface")?)?,
                    ))
                })
                .collect(),
        }
    }
}

/// One theme part. `part` is the package part its picture fills resolve against.
#[derive(Default)]
pub(super) struct Theme<'a> {
    pub(super) part: String,
    colors: BTreeMap<String, Color>,
    major: ThemeFonts,
    minor: ThemeFonts,
    formats: Option<XmlNode<'a>>,
}

impl<'a> Theme<'a> {
    pub(super) fn parse(part: &str, root: XmlNode<'a>) -> Self {
        let elements = root.child("themeElements");
        let mut colors = BTreeMap::new();
        for entry in elements
            .and_then(|node| node.child("clrScheme"))
            .into_iter()
            .flat_map(XmlNode::children)
        {
            if let Some(color) = entry.children().find_map(base_color) {
                colors.insert(entry.name().to_string(), color);
            }
        }
        let fonts = elements.and_then(|node| node.child("fontScheme"));
        Self {
            part: part.to_string(),
            colors,
            major: ThemeFonts::parse(fonts.and_then(|node| node.child("majorFont"))),
            minor: ThemeFonts::parse(fonts.and_then(|node| node.child("minorFont"))),
            formats: elements.and_then(|node| node.child("fmtScheme")),
        }
    }

    pub(super) fn color(&self, name: &str) -> Option<Color> {
        self.colors.get(name).copied().or(match name {
            "dk1" => Some(Color::BLACK),
            "lt1" => Some(Color::WHITE),
            "dk2" => Some(Color::rgb(0x44, 0x54, 0x6A)),
            "lt2" => Some(Color::rgb(0xE7, 0xE6, 0xE6)),
            "accent1" => Some(Color::rgb(0x44, 0x72, 0xC4)),
            "accent2" => Some(Color::rgb(0xED, 0x7D, 0x31)),
            "accent3" => Some(Color::rgb(0xA5, 0xA5, 0xA5)),
            "accent4" => Some(Color::rgb(0xFF, 0xC0, 0x00)),
            "accent5" => Some(Color::rgb(0x5B, 0x9B, 0xD5)),
            "accent6" => Some(Color::rgb(0x70, 0xAD, 0x47)),
            "hlink" => Some(Color::rgb(0x05, 0x63, 0xC1)),
            "folHlink" => Some(Color::rgb(0x95, 0x4F, 0x72)),
            _ => None,
        })
    }

    /// A theme font by its `+mj-lt` style token or its Word `minorEastAsia` style token.
    pub(super) fn font(&self, token: &str, script: &str) -> Option<String> {
        let fonts = if token.starts_with("+mj") || token.starts_with("major") {
            &self.major
        } else {
            &self.minor
        };
        if token.ends_with("ea") || token.ends_with("EastAsia") {
            fonts
                .east_asian
                .clone()
                .or_else(|| fonts.scripts.get(script).cloned())
        } else {
            fonts.latin.clone()
        }
    }

    fn style_entry(&self, list: &str, index: usize) -> Option<XmlNode<'a>> {
        self.formats?
            .child(list)?
            .children()
            .nth(index.checked_sub(1)?)
    }
}

/// Maps the names a slide uses (`bg1`, `tx1`) to the theme's own slots.
#[derive(Clone)]
pub(super) struct ColorMap(BTreeMap<String, String>);

impl Default for ColorMap {
    fn default() -> Self {
        Self(
            [
                ("bg1", "lt1"),
                ("tx1", "dk1"),
                ("bg2", "lt2"),
                ("tx2", "dk2"),
            ]
            .into_iter()
            .map(|(from, to)| (from.to_string(), to.to_string()))
            .collect(),
        )
    }
}

impl ColorMap {
    pub(super) fn parse(node: XmlNode<'_>) -> Self {
        let mut map = Self::default();
        for name in [
            "bg1", "tx1", "bg2", "tx2", "accent1", "accent2", "accent3", "accent4", "accent5",
            "accent6", "hlink", "folHlink",
        ] {
            if let Some(target) = node.attr(name) {
                map.0.insert(name.to_string(), target.into_owned());
            }
        }
        map
    }
}

#[derive(Clone, Copy)]
pub(super) struct Palette<'a> {
    pub(super) theme: &'a Theme<'a>,
    pub(super) map: &'a ColorMap,
    /// What `phClr` stands for inside a theme style.
    pub(super) placeholder: Option<Color>,
}

fn base_color(node: XmlNode<'_>) -> Option<Color> {
    let color = match node.name() {
        "srgbClr" => Color::from_hex(&node.attr("val")?)?,
        "sysClr" => node
            .attr("lastClr")
            .and_then(|value| Color::from_hex(&value))
            .unwrap_or(match node.attr("val").as_deref() {
                Some("window") => Color::WHITE,
                _ => Color::BLACK,
            }),
        "scrgbClr" => {
            let channel = |name| to_srgb((percent(node, name).unwrap_or(0.0)).clamp(0.0, 1.0));
            Color {
                r: channel("r"),
                g: channel("g"),
                b: channel("b"),
                a: 1.0,
            }
        }
        "hslClr" => from_hsl(
            node.number("hue")? / 21_600_000.0,
            percent(node, "sat")?.clamp(0.0, 1.0),
            percent(node, "lum")?.clamp(0.0, 1.0),
            1.0,
        ),
        "prstClr" => named_color(&node.attr("val")?)?,
        _ => return None,
    };
    Some(color)
}

/// A DrawingML percentage: `50000` or `50%`.
fn percent(node: XmlNode<'_>, name: &str) -> Option<f64> {
    let value = node.attr(name)?;
    match value.strip_suffix('%') {
        Some(value) => value.parse::<f64>().ok().map(|value| value / 100.0),
        None => value.parse::<f64>().ok().map(|value| value / 100_000.0),
    }
    .filter(|value| value.is_finite())
}

pub(super) fn named_color(name: &str) -> Option<Color> {
    let hex = match name.to_ascii_lowercase().as_str() {
        "black" => 0x000000,
        "white" => 0xFFFFFF,
        "red" => 0xFF0000,
        "green" => 0x008000,
        "lime" => 0x00FF00,
        "blue" => 0x0000FF,
        "yellow" => 0xFFFF00,
        "cyan" | "aqua" => 0x00FFFF,
        "magenta" | "fuchsia" => 0xFF00FF,
        "gray" | "grey" => 0x808080,
        "ltgray" | "lightgray" => 0xD3D3D3,
        "dkgray" | "darkgray" => 0xA9A9A9,
        "silver" => 0xC0C0C0,
        "orange" => 0xFFA500,
        "purple" => 0x800080,
        "navy" | "dkblue" | "darkblue" => 0x00008B,
        "teal" => 0x008080,
        "maroon" | "dkred" | "darkred" => 0x8B0000,
        "olive" => 0x808000,
        "brown" => 0xA52A2A,
        "pink" => 0xFFC0CB,
        "gold" => 0xFFD700,
        "dkgreen" | "darkgreen" => 0x006400,
        "darkcyan" => 0x008B8B,
        "darkmagenta" => 0x8B008B,
        "darkyellow" => 0x808000,
        _ => return None,
    };
    Some(Color::rgb((hex >> 16) as u8, (hex >> 8) as u8, hex as u8))
}

impl<'a> Palette<'a> {
    pub(super) fn with_placeholder(self, placeholder: Option<Color>) -> Self {
        Self {
            placeholder,
            ..self
        }
    }

    pub(super) fn scheme(self, name: &str) -> Option<Color> {
        if name == "phClr" {
            return self.placeholder;
        }
        let name = self.map.0.get(name).map_or(name, String::as_str);
        self.theme.color(name)
    }

    /// The colour described by one of `parent`'s children.
    pub(super) fn color_in(self, parent: XmlNode<'_>) -> Option<Color> {
        parent.children().find_map(|child| self.color(child))
    }

    pub(super) fn color(self, node: XmlNode<'_>) -> Option<Color> {
        let base = if node.is("schemeClr") {
            self.scheme(&node.attr("val")?)?
        } else {
            base_color(node)?
        };
        Some(node.children().fold(base, |color, change| {
            let Some(value) = percent(change, "val") else {
                return color;
            };
            match change.name() {
                "tint" => color.map_linear(|channel| channel * value + (1.0 - value)),
                "shade" => color.map_linear(|channel| channel * value),
                "lumMod" => color.map_hsl(|h, s, l| (h, s, l * value)),
                "lumOff" => color.map_hsl(|h, s, l| (h, s, l + value)),
                "satMod" => color.map_hsl(|h, s, l| (h, s * value, l)),
                "satOff" => color.map_hsl(|h, s, l| (h, s + value, l)),
                "alpha" => Color { a: value, ..color },
                "alphaMod" => Color {
                    a: color.a * value,
                    ..color
                },
                "alphaOff" => Color {
                    a: color.a + value,
                    ..color
                },
                _ => color,
            }
        }))
    }

    /// The fill among `parent`'s children, or `None` when it leaves the fill to its style.
    pub(super) fn fill_in(self, parent: XmlNode<'_>) -> Option<Fill> {
        parent.children().find_map(|child| self.fill(child))
    }

    pub(super) fn fill(self, node: XmlNode<'_>) -> Option<Fill> {
        match node.name() {
            "noFill" => Some(Fill::None),
            "solidFill" => Some(self.color_in(node).map_or(Fill::None, Fill::Solid)),
            "gradFill" => Some(self.gradient(node)),
            "pattFill" => {
                let front = node.child("fgClr").and_then(|color| self.color_in(color));
                let back = node.child("bgClr").and_then(|color| self.color_in(color));
                let share = node
                    .attr("prst")
                    .and_then(|name| name.strip_prefix("pct")?.parse::<f64>().ok())
                    .map_or(0.3, |value| value / 100.0);
                Some(match (front, back) {
                    (Some(front), Some(back)) => Fill::Solid(back.mix(front, share)),
                    (Some(color), None) | (None, Some(color)) => Fill::Solid(color),
                    (None, None) => Fill::None,
                })
            }
            "blipFill" => Some(Fill::Picture(PictureFill::parse(node)?)),
            _ => None,
        }
    }

    fn gradient(self, node: XmlNode<'_>) -> Fill {
        let mut stops = node
            .child("gsLst")
            .into_iter()
            .flat_map(XmlNode::children)
            .filter_map(|stop| Some((percent(stop, "pos")?.clamp(0.0, 1.0), self.color_in(stop)?)))
            .take(MAX_GRADIENT_STOPS)
            .collect::<Vec<_>>();
        stops.sort_by(|left, right| left.0.total_cmp(&right.0));
        match stops.as_slice() {
            [] => Fill::None,
            [(_, color)] => Fill::Solid(*color),
            _ => Fill::Gradient {
                angle: node
                    .child("lin")
                    .and_then(|linear| linear.number("ang"))
                    .map(|angle| angle / 60_000.0),
                stops,
            },
        }
    }

    /// The theme fill a `fillRef` or `bgRef` points to.
    pub(super) fn styled_fill(self, reference: XmlNode<'_>) -> Option<Fill> {
        let index = reference.number("idx")? as usize;
        let palette = self.with_placeholder(self.color_in(reference));
        let node = match index {
            0 => return Some(Fill::None),
            1..=999 => self.theme.style_entry("fillStyleLst", index),
            _ => self
                .theme
                .style_entry("bgFillStyleLst", index.saturating_sub(1000)),
        };
        match node {
            Some(node) => palette.fill(node),
            None => palette.placeholder.map(Fill::Solid),
        }
    }

    pub(super) fn line(self, node: XmlNode<'_>) -> Line {
        let mut line = Line {
            width: node.number("w").map(|width| width / OFFICE_EMUS_PER_DIP),
            ..Line::default()
        };
        match self.fill_in(node) {
            Some(Fill::None) => line.hidden = Some(true),
            Some(Fill::Solid(color)) => line.color = Some(color),
            Some(Fill::Gradient { stops, .. }) => line.color = stops.first().map(|stop| stop.1),
            _ => {}
        }
        if line.color.is_some() {
            line.hidden = Some(false);
        }
        line.dash = node
            .child("prstDash")
            .and_then(|dash| dash.attr("val"))
            .and_then(|dash| match dash.as_ref() {
                "sysDot" | "dot" => Some("dot"),
                "solid" => None,
                _ => Some("dash"),
            });
        let arrow = |name| {
            node.child(name)
                .and_then(|end| end.attr("type"))
                .is_some_and(|kind| kind != "none")
        };
        line.head = arrow("headEnd");
        line.tail = arrow("tailEnd");
        line
    }

    /// The theme line a `lnRef` points to.
    pub(super) fn styled_line(self, reference: XmlNode<'_>) -> Option<Line> {
        let index = reference.number("idx")? as usize;
        if index == 0 {
            return None;
        }
        let palette = self.with_placeholder(self.color_in(reference));
        let mut line = self
            .theme
            .style_entry("lnStyleLst", index)
            .map(|node| palette.line(node))
            .unwrap_or_default();
        line.color = line.color.or(palette.placeholder);
        Some(line)
    }
}

#[derive(Clone, Debug, PartialEq)]
pub(super) struct PictureFill {
    pub(super) relationship: String,
    /// Fractions cut from the left, top, right and bottom of the picture.
    pub(super) crop: Option<[f64; 4]>,
    pub(super) opacity: Option<f64>,
}

impl PictureFill {
    pub(super) fn parse(node: XmlNode<'_>) -> Option<Self> {
        let blip = node.child("blip")?;
        let relationship = blip.attr("embed")?.into_owned();
        let crop = node.child("srcRect").map(|rect| {
            ["l", "t", "r", "b"].map(|name| percent(rect, name).unwrap_or(0.0).clamp(-4.0, 0.99))
        });
        Some(Self {
            relationship,
            crop: crop.filter(|crop| crop.iter().any(|edge| edge.abs() > 0.0005)),
            opacity: blip
                .child("alphaModFix")
                .and_then(|alpha| percent(alpha, "amt"))
                .filter(|amount| *amount < 0.995),
        })
    }
}

#[derive(Clone, Debug, PartialEq)]
pub(super) enum Fill {
    None,
    Solid(Color),
    Gradient {
        /// Clockwise degrees from left to right, or `None` for a radial gradient.
        angle: Option<f64>,
        stops: Vec<(f64, Color)>,
    },
    Picture(PictureFill),
}

impl Fill {
    /// One colour that stands for the whole fill.
    pub(super) fn average(&self) -> Option<Color> {
        match self {
            Self::Solid(color) => Some(*color),
            Self::Gradient { stops, .. } => {
                let (first, last) = (stops.first()?.1, stops.last()?.1);
                Some(first.mix(last, 0.5))
            }
            Self::None | Self::Picture(_) => None,
        }
    }

    pub(super) fn gradient(&self) -> Option<OfficeGradientDto> {
        let Self::Gradient { angle, stops } = self else {
            return None;
        };
        Some(OfficeGradientDto {
            angle: *angle,
            stops: stops
                .iter()
                .map(|(offset, color)| OfficeGradientStopDto {
                    offset: *offset,
                    color: color.hex(),
                })
                .collect(),
        })
    }
}

#[derive(Clone, Debug, Default, PartialEq)]
pub(super) struct Line {
    pub(super) color: Option<Color>,
    pub(super) width: Option<f64>,
    pub(super) hidden: Option<bool>,
    pub(super) dash: Option<&'static str>,
    pub(super) head: bool,
    pub(super) tail: bool,
}

impl Line {
    /// This line with whatever it leaves open taken from `base`.
    pub(super) fn or(self, base: Self) -> Self {
        Self {
            color: self.color.or(base.color),
            width: self.width.or(base.width),
            hidden: self.hidden.or(base.hidden),
            dash: self.dash.or(base.dash),
            head: self.head || base.head,
            tail: self.tail || base.tail,
        }
    }

    pub(super) fn is_visible(&self) -> bool {
        self.color.is_some() && self.hidden != Some(true)
    }
}
