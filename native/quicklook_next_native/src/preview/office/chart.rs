//! Simple drawings of the common chart types from the values cached in a chart part.
use std::f64::consts::PI;
use std::fmt::Write;

use super::super::types::{OfficeBlockDto, OfficeLayoutItemDto, OfficeParagraphDto, OfficeRunDto};
use super::drawing_text::text_width;
use super::geometry::round;
use super::shapes::Frame;
use super::theme::{Color, Fill, Palette};
use super::xml::XmlNode;

#[cfg(test)]
mod tests;

const MAX_SERIES: usize = 24;
const MAX_POINTS: usize = 400;
const LABEL_SIZE: f64 = 12.0;

struct Series {
    name: String,
    categories: Vec<String>,
    /// X values of a scatter chart.
    positions: Vec<f64>,
    values: Vec<Option<f64>>,
    color: Color,
    point_colors: Vec<(usize, Color)>,
}

impl Series {
    /// Gives every slice its own theme colour unless the file sets one.
    fn color_slices(&mut self, colors: ChartColors<'_>) {
        let count = self.values.len();
        for index in 0..count {
            if !self.point_colors.iter().any(|(point, _)| *point == index) {
                self.point_colors.push((index, colors.color(index, count)));
            }
        }
    }
}

#[derive(Clone, Copy, PartialEq)]
enum Kind {
    Column,
    Bar,
    Line,
    Area,
    Pie,
    Doughnut,
    Scatter,
}

struct Plot {
    kind: Kind,
    stacked: bool,
    percent: bool,
    gap: f64,
    series: Vec<Series>,
}

/// The colours a chart style gives to series without colours of their own.
#[derive(Clone, Copy)]
struct ChartColors<'a> {
    palette: Palette<'a>,
    /// Numbered as in the first row of styles: greys, all accents, then shades of one accent each.
    pattern: usize,
}

impl<'a> ChartColors<'a> {
    fn parse(root: XmlNode<'_>, palette: Palette<'a>) -> Self {
        let own = root.child("style").and_then(|node| node.number("val"));
        // Newer files wrap the style, counted from 101, with the old number as the fallback.
        let wrapped = || {
            root.children()
                .filter(|child| child.is("AlternateContent"))
                .find_map(|child| child.path(&["Fallback", "style"])?.number("val"))
        };
        let style = own.or_else(wrapped).unwrap_or(2.0);
        Self {
            palette,
            pattern: if (1.0..=48.0).contains(&style) {
                (style as usize - 1) % 8
            } else {
                1
            },
        }
    }

    fn color(self, index: usize, count: usize) -> Color {
        let accent = |number: usize| {
            self.palette
                .scheme(&format!("accent{}", number % 6 + 1))
                .unwrap_or(Color::rgb(0x44, 0x72, 0xC4))
        };
        if self.pattern == 1 {
            let base = accent(index);
            return match index / 6 {
                0 => base,
                1 => base.mix(Color::BLACK, 0.35),
                _ => base.mix(Color::WHITE, 0.4),
            };
        }
        // Shades run from dark to light over the whole chart.
        let place = (index + 1) as f64 / (count.max(index + 1) + 1) as f64;
        if self.pattern == 0 {
            let text = self.palette.scheme("tx1").unwrap_or(Color::BLACK);
            return text.mix(Color::WHITE, 0.2 + 0.6 * place);
        }
        let base = accent(self.pattern - 2);
        if place < 0.5 {
            base.mix(Color::BLACK, 0.5 - place)
        } else {
            base.mix(Color::WHITE, place - 0.5)
        }
    }
}

pub(super) fn render(
    root: XmlNode<'_>,
    palette: Palette<'_>,
    frame: Frame,
) -> Vec<OfficeLayoutItemDto> {
    let mut canvas = Canvas {
        frame,
        text: palette.scheme("tx1").unwrap_or(Color::BLACK),
        items: Vec::new(),
    };
    let chart = root.child("chart").unwrap_or(root);
    let Some(area) = chart.child("plotArea") else {
        return Vec::new();
    };
    let plots = read_plots(area, ChartColors::parse(root, palette));
    if plots.iter().all(|plot| plot.series.is_empty()) || frame.width < 40.0 || frame.height < 30.0
    {
        return Vec::new();
    }
    if let Some(Fill::Solid(color)) = root.child("spPr").and_then(|node| palette.fill_in(node)) {
        canvas.shape(0.0, 0.0, frame.width, frame.height, None, color);
    }

    let mut plot = PlotArea {
        x: 8.0,
        y: 8.0,
        width: frame.width - 16.0,
        height: frame.height - 16.0,
    };
    if let Some(title) = chart_title(chart, &plots) {
        canvas.label([0.0, plot.y, frame.width, 24.0], &title, 18.0, "center");
        plot.y += 30.0;
        plot.height -= 30.0;
    }
    if let Some(legend) = chart.child("legend") {
        let position = legend
            .child("legendPos")
            .and_then(|node| node.attr("val"))
            .unwrap_or_default();
        draw_legend(&mut canvas, &mut plot, &position, &plots);
    }
    if plot.width < 20.0 || plot.height < 20.0 {
        return canvas.items;
    }
    match plots.first().map(|plot| plot.kind) {
        Some(Kind::Pie | Kind::Doughnut) => draw_pie(&mut canvas, &plot, &plots[0]),
        _ => draw_axes_chart(&mut canvas, plot, &plots, area),
    }
    canvas.items
}

struct PlotArea {
    x: f64,
    y: f64,
    width: f64,
    height: f64,
}

struct Canvas {
    frame: Frame,
    text: Color,
    items: Vec<OfficeLayoutItemDto>,
}

impl Canvas {
    fn item(&self, x: f64, y: f64, width: f64, height: f64) -> OfficeLayoutItemDto {
        OfficeLayoutItemDto {
            kind: "shape".to_string(),
            x: round(self.frame.x + x),
            y: round(self.frame.y + y),
            width: round(width.max(0.0)),
            height: round(height.max(0.0)),
            ..OfficeLayoutItemDto::default()
        }
    }

    fn shape(&mut self, x: f64, y: f64, w: f64, h: f64, path: Option<String>, fill: Color) {
        let mut item = self.item(x, y, w, h);
        item.shape = path.is_some().then(|| "path".to_string());
        item.path = path;
        item.fill_color = Some(fill.hex());
        self.items.push(item);
    }

    fn stroke(&mut self, area: &PlotArea, path: String, color: Color, width: f64) {
        let mut item = self.item(area.x, area.y, area.width, area.height);
        item.shape = Some("path".to_string());
        item.path = Some(path);
        item.stroke_color = Some(color.hex());
        item.stroke_width = width;
        self.items.push(item);
    }

    /// Writes one line of text into `place`, given as x, y, width and height.
    fn label(&mut self, place: [f64; 4], text: &str, size: f64, alignment: &'static str) {
        let [x, y, width, height] = place;
        let text: String = text.chars().take(80).collect();
        if text.trim().is_empty() {
            return;
        }
        let mut item = self.item(x, y, width, height);
        item.vertical_alignment = Some("center");
        item.no_wrap = true;
        item.blocks = vec![OfficeBlockDto {
            paragraph: Some(Box::new(OfficeParagraphDto {
                runs: vec![OfficeRunDto {
                    text,
                    font_size: size,
                    color: Some(self.text.hex()),
                    ..OfficeRunDto::default()
                }],
                alignment: Some(alignment).filter(|value| *value != "left"),
                ..OfficeParagraphDto::default()
            })),
            ..OfficeBlockDto::default()
        }];
        self.items.push(item);
    }
}

fn read_plots(area: XmlNode<'_>, colors: ChartColors<'_>) -> Vec<Plot> {
    let mut plots = Vec::new();
    let mut series_count = 0;
    let all_series = area
        .children()
        .flat_map(XmlNode::children)
        .filter(|child| child.is("ser"))
        .count()
        .min(MAX_SERIES);
    for node in area.children() {
        let kind = match node.name() {
            "barChart" | "bar3DChart" => {
                let direction = node.child("barDir").and_then(|node| node.attr("val"));
                if direction.as_deref() == Some("bar") {
                    Kind::Bar
                } else {
                    Kind::Column
                }
            }
            "lineChart" | "line3DChart" | "stockChart" | "radarChart" => Kind::Line,
            "areaChart" | "area3DChart" => Kind::Area,
            "pieChart" | "pie3DChart" | "ofPieChart" => Kind::Pie,
            "doughnutChart" => Kind::Doughnut,
            "scatterChart" | "bubbleChart" => Kind::Scatter,
            _ => continue,
        };
        let grouping = node.child("grouping").and_then(|node| node.attr("val"));
        let mut series = Vec::new();
        for item in node.children().filter(|child| child.is("ser")) {
            if series_count >= MAX_SERIES {
                break;
            }
            let color = colors.color(series_count, all_series);
            let mut item = read_series(item, colors.palette, color);
            if matches!(kind, Kind::Pie | Kind::Doughnut) {
                item.color_slices(colors);
            }
            series.push(item);
            series_count += 1;
        }
        plots.push(Plot {
            kind,
            stacked: matches!(grouping.as_deref(), Some("stacked" | "percentStacked")),
            percent: grouping.as_deref() == Some("percentStacked"),
            gap: node
                .child("gapWidth")
                .and_then(|node| node.number("val"))
                .map_or(1.5, |gap| (gap / 100.0).clamp(0.0, 5.0)),
            series,
        });
    }
    plots
}

fn read_series(node: XmlNode<'_>, palette: Palette<'_>, default_color: Color) -> Series {
    let points = |name: &str| {
        let mut points: Vec<Option<String>> = Vec::new();
        let cache = node
            .child(name)
            .and_then(|data| find_cache(data))
            .into_iter()
            .flat_map(XmlNode::children)
            .filter(|child| child.is("pt"));
        for point in cache.take(MAX_POINTS) {
            let position = point.number("idx").unwrap_or(0.0).max(0.0) as usize;
            if position < MAX_POINTS {
                if points.len() <= position {
                    points.resize(position + 1, None);
                }
                points[position] = point.child("v").map(XmlNode::text);
            }
        }
        points
    };
    let numbers = |name: &str| {
        points(name)
            .into_iter()
            .map(|value| {
                value?
                    .trim()
                    .parse::<f64>()
                    .ok()
                    .filter(|value| value.is_finite())
            })
            .collect::<Vec<_>>()
    };
    let color_of = |node: XmlNode<'_>| {
        let properties = node.child("spPr")?;
        palette
            .fill_in(properties)
            .and_then(|fill| fill.average())
            .or_else(|| palette.line(properties.child("ln")?).color)
    };
    let values = numbers("val");
    Series {
        name: points("tx")
            .into_iter()
            .flatten()
            .collect::<Vec<_>>()
            .join(" "),
        categories: points("cat")
            .into_iter()
            .map(Option::unwrap_or_default)
            .collect(),
        positions: numbers("xVal")
            .into_iter()
            .enumerate()
            .map(|(index, value)| value.unwrap_or(index as f64 + 1.0))
            .collect(),
        values: if values.is_empty() {
            numbers("yVal")
        } else {
            values
        },
        color: color_of(node).unwrap_or(default_color),
        point_colors: node
            .children()
            .filter(|child| child.is("dPt"))
            .take(MAX_POINTS)
            .filter_map(|point| {
                Some((
                    point.child("idx")?.number("val")? as usize,
                    color_of(point)?,
                ))
            })
            .collect(),
    }
}

/// The element that holds the cached points; multi-level categories keep their innermost level.
fn find_cache(node: XmlNode<'_>) -> Option<XmlNode<'_>> {
    if node.child("pt").is_some() {
        return Some(node);
    }
    node.children().find_map(find_cache)
}

fn chart_title(chart: XmlNode<'_>, plots: &[Plot]) -> Option<String> {
    if let Some(title) = chart.child("title") {
        let mut text = String::new();
        collect_text(title, &mut text);
        if !text.trim().is_empty() {
            return Some(text);
        }
    }
    let deleted = chart
        .child("autoTitleDeleted")
        .is_some_and(|node| node.flag("val") != Some(false));
    let mut series = plots.iter().flat_map(|plot| &plot.series);
    let only = series.next().filter(|_| series.next().is_none())?;
    (!deleted && !only.name.trim().is_empty()).then(|| only.name.clone())
}

fn collect_text(node: XmlNode<'_>, text: &mut String) {
    for child in node.children() {
        if child.is("t") || child.is("v") {
            text.push_str(&child.text());
        } else {
            collect_text(child, text);
        }
    }
}

fn draw_legend(canvas: &mut Canvas, plot: &mut PlotArea, position: &str, plots: &[Plot]) {
    let mut entries: Vec<(String, Color)> = Vec::new();
    for plot in plots {
        if matches!(plot.kind, Kind::Pie | Kind::Doughnut) {
            if let Some(series) = plot.series.first() {
                entries.extend(
                    series
                        .values
                        .iter()
                        .enumerate()
                        .map(|(index, _)| (category(series, index), slice_color(series, index))),
                );
            }
        } else {
            entries.extend(
                plot.series
                    .iter()
                    .map(|series| (series.name.clone(), series.color)),
            );
        }
    }
    entries.retain(|(name, _)| !name.trim().is_empty());
    if entries.is_empty() {
        return;
    }
    let width_of = |name: &str| 22.0 + text_width(name, LABEL_SIZE);
    let mut draw = |x: f64, y: f64, width: f64, name: &str, color: Color| {
        canvas.shape(x, y + 5.0, 9.0, 9.0, None, color);
        canvas.label([x + 14.0, y, width - 14.0, 19.0], name, LABEL_SIZE, "left");
    };
    if matches!(position, "r" | "l" | "tr" | "") {
        let widest = entries
            .iter()
            .map(|(name, _)| width_of(name))
            .fold(0.0, f64::max)
            .min(plot.width * 0.35);
        let visible = entries.len().min((plot.height / 20.0) as usize);
        let x = if position == "l" {
            plot.x
        } else {
            plot.x + plot.width - widest
        };
        let top = plot.y + (plot.height - visible as f64 * 20.0) / 2.0;
        for (index, (name, color)) in entries.iter().take(visible).enumerate() {
            draw(x, top + index as f64 * 20.0, widest, name, *color);
        }
        plot.width -= widest + 10.0;
        if position == "l" {
            plot.x += widest + 10.0;
        }
        return;
    }
    let mut total = 0.0;
    let visible = entries
        .iter()
        .take_while(|(name, _)| {
            total += width_of(name) + 12.0;
            total <= plot.width
        })
        .count()
        .max(1);
    let used: f64 = entries[..visible]
        .iter()
        .map(|(name, _)| width_of(name) + 12.0)
        .sum();
    let y = if position == "t" {
        plot.y
    } else {
        plot.y + plot.height - 20.0
    };
    let mut x = plot.x + (plot.width - used).max(0.0) / 2.0;
    for (name, color) in &entries[..visible] {
        let width = width_of(name);
        draw(x, y, width, name, *color);
        x += width + 12.0;
    }
    plot.height -= 26.0;
    if position == "t" {
        plot.y += 26.0;
    }
}

fn category(series: &Series, index: usize) -> String {
    series
        .categories
        .get(index)
        .cloned()
        .unwrap_or_else(|| (index + 1).to_string())
}

fn slice_color(series: &Series, index: usize) -> Color {
    series
        .point_colors
        .iter()
        .find(|(point, _)| *point == index)
        .map_or(series.color, |(_, color)| *color)
}

fn draw_pie(canvas: &mut Canvas, area: &PlotArea, plot: &Plot) {
    let Some(series) = plot.series.first() else {
        return;
    };
    let total: f64 = series
        .values
        .iter()
        .flatten()
        .map(|value| value.abs())
        .sum();
    if total <= 0.0 {
        return;
    }
    let size = area.width.min(area.height);
    let radius = size / 2.0;
    let left = area.x + (area.width - size) / 2.0;
    let top = area.y + (area.height - size) / 2.0;
    let hole = if plot.kind == Kind::Doughnut {
        0.55
    } else {
        0.0
    };
    let at = |turn: f64, scale: f64| {
        let angle = turn * 2.0 * PI - PI / 2.0;
        (
            round(radius + radius * scale * angle.cos()),
            round(radius + radius * scale * angle.sin()),
        )
    };
    let mut turn = 0.0;
    for (index, value) in series.values.iter().enumerate() {
        let share = value.unwrap_or(0.0).abs() / total;
        if share <= 0.0 {
            continue;
        }
        // Short chords are exact enough at this size and need no arc flags.
        let steps = (share * 72.0).ceil().max(2.0) as usize;
        let mut path = String::from("F1");
        for step in 0..=steps {
            let point = at(turn + share * step as f64 / steps as f64, 1.0);
            let _ = write!(
                path,
                "{}{},{}",
                if step == 0 { 'M' } else { 'L' },
                point.0,
                point.1
            );
        }
        if hole > 0.0 {
            for step in (0..=steps).rev() {
                let point = at(turn + share * step as f64 / steps as f64, hole);
                let _ = write!(path, "L{},{}", point.0, point.1);
            }
        } else {
            let _ = write!(path, "L{},{}", round(radius), round(radius));
        }
        path.push('Z');
        let color = slice_color(series, index);
        canvas.shape(left, top, size, size, Some(path), color);
        if share >= 0.04 {
            let middle = at(turn + share / 2.0, if hole > 0.0 { 0.78 } else { 0.68 });
            let text = canvas.text;
            canvas.text = if color.is_dark() {
                Color::WHITE
            } else {
                Color::BLACK
            };
            canvas.label(
                [left + middle.0 - 24.0, top + middle.1 - 9.0, 48.0, 18.0],
                &format!("{:.0}%", share * 100.0),
                LABEL_SIZE,
                "center",
            );
            canvas.text = text;
        }
        turn += share;
    }
}

/// A rounded step that splits `span` into about five parts.
fn nice_step(span: f64) -> f64 {
    let raw = (span / 5.0).max(f64::MIN_POSITIVE);
    let magnitude = 10f64.powf(raw.log10().floor());
    let share = raw / magnitude;
    let nice = if share <= 1.0 {
        1.0
    } else if share <= 2.0 {
        2.0
    } else if share <= 5.0 {
        5.0
    } else {
        10.0
    };
    nice * magnitude
}

fn number_label(value: f64, percent: bool) -> String {
    if percent {
        return format!("{:.0}%", value * 100.0);
    }
    let size = value.abs();
    if size >= 1e9 {
        format!("{:.1}B", value / 1e9)
    } else if size >= 1e6 {
        format!("{:.1}M", value / 1e6)
    } else if size >= 1000.0 || (value - value.round()).abs() < 1e-9 {
        format!("{value:.0}")
    } else {
        let text = format!("{value:.3}");
        text.trim_end_matches('0').trim_end_matches('.').to_string()
    }
}

struct Axis {
    min: f64,
    max: f64,
    step: f64,
}

impl Axis {
    fn new(values: impl Iterator<Item = f64>, from_zero: bool, fixed: [Option<f64>; 2]) -> Self {
        let (mut min, mut max) = values.fold((f64::INFINITY, f64::NEG_INFINITY), |range, value| {
            (range.0.min(value), range.1.max(value))
        });
        if !min.is_finite() || !max.is_finite() {
            (min, max) = (0.0, 1.0);
        }
        // Office starts at zero unless the values sit close together far away from it.
        if from_zero || (min > 0.0 && (max - min) > max * 0.16) {
            min = min.min(0.0);
        }
        if from_zero || (max < 0.0 && (max - min) > -min * 0.16) {
            max = max.max(0.0);
        }
        if max - min < f64::EPSILON * max.abs().max(1.0) {
            max = min + 1.0;
        }
        let step = nice_step(max - min);
        let top = (max / step).ceil() * step;
        let min = fixed[0].unwrap_or((min / step).floor() * step);
        let max = fixed[1].unwrap_or(if top <= max { top + step } else { top });
        if max <= min {
            return Self {
                min,
                max: min + 1.0,
                step: 0.2,
            };
        }
        Self {
            min,
            max,
            step: nice_step(max - min),
        }
    }

    fn share(&self, value: f64) -> f64 {
        ((value - self.min) / (self.max - self.min)).clamp(0.0, 1.0)
    }

    fn ticks(&self) -> Vec<f64> {
        let first = (self.min / self.step).ceil() as i64;
        (0..=12)
            .map(|index| (first + index) as f64 * self.step)
            .take_while(|value| *value <= self.max + self.step * 0.001)
            .collect()
    }
}

fn axis_limits(area: XmlNode<'_>, index: usize) -> [Option<f64>; 2] {
    let scaling = area
        .children()
        .filter(|child| child.is("valAx"))
        .nth(index)
        .and_then(|axis| axis.child("scaling"));
    ["min", "max"].map(|name| scaling?.child(name)?.number("val"))
}

fn draw_axes_chart(canvas: &mut Canvas, mut area: PlotArea, plots: &[Plot], node: XmlNode<'_>) {
    let horizontal = plots.iter().any(|plot| plot.kind == Kind::Bar);
    let scatter = plots.iter().all(|plot| plot.kind == Kind::Scatter);
    let percent = plots.iter().any(|plot| plot.percent);
    let count = plots
        .iter()
        .flat_map(|plot| &plot.series)
        .map(|series| series.values.len().max(series.categories.len()))
        .max()
        .unwrap_or(0);
    if count == 0 {
        return;
    }
    let stacks = plots
        .iter()
        .map(|plot| stack(plot, count))
        .collect::<Vec<_>>();
    let from_zero = plots
        .iter()
        .any(|plot| matches!(plot.kind, Kind::Column | Kind::Bar | Kind::Area));
    let axis = Axis::new(
        stacks
            .iter()
            .flatten()
            .flatten()
            .flat_map(|span| [span.0, span.1]),
        from_zero,
        axis_limits(node, usize::from(scatter)),
    );
    let positions = scatter.then(|| {
        Axis::new(
            plots
                .iter()
                .flat_map(|plot| &plot.series)
                .flat_map(|series| series.positions.iter().copied()),
            false,
            axis_limits(node, 0),
        )
    });
    let categories = plots
        .iter()
        .flat_map(|plot| &plot.series)
        .find(|series| !series.categories.is_empty())
        .or_else(|| plots.iter().flat_map(|plot| &plot.series).next());
    let names = (0..count)
        .map(|index| categories.map_or_else(String::new, |series| category(series, index)))
        .collect::<Vec<_>>();
    let ticks = axis.ticks();
    let tick_width = ticks
        .iter()
        .map(|value| text_width(&number_label(*value, percent), LABEL_SIZE))
        .fold(0.0, f64::max)
        + 8.0;
    let left = if horizontal {
        names
            .iter()
            .map(|name| text_width(name, LABEL_SIZE) + 8.0)
            .fold(0.0, f64::max)
            .min(area.width * 0.35)
    } else {
        tick_width
    };
    area.x += left;
    area.width -= left;
    area.height -= 20.0;
    if area.width < 10.0 || area.height < 10.0 {
        return;
    }

    let grid = canvas.text.mix(Color::rgb(128, 128, 128), 0.6);
    let grid = Color { a: 0.35, ..grid };
    let mut lines = String::from("F1");
    for value in &ticks {
        let share = axis.share(*value);
        let label = number_label(*value, percent);
        if horizontal {
            let x = round(area.width * share);
            let _ = write!(lines, "M{x},0L{x},{}", round(area.height));
            canvas.label(
                [area.x + x - 30.0, area.y + area.height + 2.0, 60.0, 18.0],
                &label,
                LABEL_SIZE,
                "center",
            );
        } else {
            let y = round(area.height * (1.0 - share));
            let _ = write!(lines, "M0,{y}L{},{y}", round(area.width));
            canvas.label(
                [area.x - left, area.y + y - 9.0, left - 6.0, 18.0],
                &label,
                LABEL_SIZE,
                "right",
            );
        }
    }
    canvas.stroke(&area, lines, grid, 1.0);

    if let Some(positions) = &positions {
        for value in positions.ticks() {
            canvas.label(
                [
                    area.x + area.width * positions.share(value) - 30.0,
                    area.y + area.height + 2.0,
                    60.0,
                    18.0,
                ],
                &number_label(value, false),
                LABEL_SIZE,
                "center",
            );
        }
    } else {
        draw_category_labels(canvas, &area, &names, left, horizontal);
    }

    for (plot, spans) in plots.iter().zip(&stacks) {
        for (index, series) in plot.series.iter().enumerate() {
            match plot.kind {
                Kind::Column | Kind::Bar => {
                    let bars = BarLayout {
                        count,
                        lanes: if plot.stacked { 1 } else { plot.series.len() },
                        lane: if plot.stacked { 0 } else { index },
                        gap: plot.gap,
                        horizontal,
                    };
                    draw_bars(canvas, &area, &axis, series, &spans[index], &bars);
                }
                _ => draw_line(
                    canvas,
                    &area,
                    &axis,
                    &LineLayout {
                        positions: positions.as_ref(),
                        count,
                    },
                    plot.kind,
                    series,
                    &spans[index],
                ),
            }
        }
    }
}

/// Where each value starts and ends on the value axis.
fn stack(plot: &Plot, count: usize) -> Vec<Vec<(f64, f64)>> {
    let mut positive = vec![0.0; count];
    let mut negative = vec![0.0; count];
    let totals = (0..count)
        .map(|index| {
            plot.series
                .iter()
                .filter_map(|series| series.values.get(index).copied().flatten())
                .map(f64::abs)
                .sum::<f64>()
        })
        .collect::<Vec<_>>();
    plot.series
        .iter()
        .map(|series| {
            (0..count)
                .map(|index| {
                    let Some(value) = series.values.get(index).copied().flatten() else {
                        return (f64::NAN, f64::NAN);
                    };
                    if !plot.stacked {
                        let base = if matches!(plot.kind, Kind::Line | Kind::Scatter) {
                            value
                        } else {
                            0.0
                        };
                        return (base, value);
                    }
                    let value = if plot.percent && totals[index] > 0.0 {
                        value / totals[index]
                    } else {
                        value
                    };
                    let sum = if value >= 0.0 {
                        &mut positive[index]
                    } else {
                        &mut negative[index]
                    };
                    let start = *sum;
                    *sum += value;
                    (start, *sum)
                })
                .collect()
        })
        .collect()
}

fn draw_category_labels(
    canvas: &mut Canvas,
    area: &PlotArea,
    names: &[String],
    left: f64,
    horizontal: bool,
) {
    let count = names.len().max(1);
    if horizontal {
        let band = area.height / count as f64;
        let every = (18.0 / band).ceil().max(1.0) as usize;
        for (index, name) in names.iter().enumerate().step_by(every) {
            let y = area.y + area.height - band * (index as f64 + 0.5) - 9.0;
            canvas.label(
                [area.x - left, y, left - 6.0, 18.0],
                name,
                LABEL_SIZE,
                "right",
            );
        }
        return;
    }
    let band = area.width / count as f64;
    let widest = names
        .iter()
        .map(|name| text_width(name, LABEL_SIZE))
        .fold(0.0, f64::max)
        .min(110.0);
    let every = ((widest + 6.0) / band).ceil().max(1.0) as usize;
    let width = (band * every as f64).max(20.0);
    for (index, name) in names.iter().enumerate().step_by(every) {
        let x = area.x + band * (index as f64 + 0.5) - width / 2.0;
        let y = area.y + area.height + 2.0;
        canvas.label([x, y, width, 18.0], name, LABEL_SIZE, "center");
    }
}

struct BarLayout {
    count: usize,
    lanes: usize,
    lane: usize,
    gap: f64,
    horizontal: bool,
}

fn draw_bars(
    canvas: &mut Canvas,
    area: &PlotArea,
    axis: &Axis,
    series: &Series,
    spans: &[(f64, f64)],
    layout: &BarLayout,
) {
    let along = if layout.horizontal {
        area.height
    } else {
        area.width
    };
    let band = along / layout.count as f64;
    let thickness = band / (layout.lanes as f64 + layout.gap);
    let mut path = String::from("F1");
    let mut special = Vec::new();
    for (index, (from, to)) in spans.iter().enumerate() {
        if !from.is_finite() || !to.is_finite() {
            continue;
        }
        let start = band * index as f64 + thickness * (layout.gap / 2.0 + layout.lane as f64);
        let (low, high) = (axis.share(from.min(*to)), axis.share(from.max(*to)));
        let (x, y, w, h) = if layout.horizontal {
            // Bar charts list their categories from the bottom up.
            (
                area.width * low,
                area.height - start - thickness,
                area.width * (high - low),
                thickness,
            )
        } else {
            (
                start,
                area.height * (1.0 - high),
                thickness,
                area.height * (high - low),
            )
        };
        let bar = format!(
            "M{},{}L{},{}L{},{}L{},{}Z",
            round(x),
            round(y),
            round(x + w),
            round(y),
            round(x + w),
            round(y + h),
            round(x),
            round(y + h)
        );
        match series
            .point_colors
            .iter()
            .find(|(point, _)| *point == index)
        {
            Some((_, color)) => special.push((bar, *color)),
            None => path.push_str(&bar),
        }
    }
    if path.len() > 2 {
        canvas.shape(
            area.x,
            area.y,
            area.width,
            area.height,
            Some(path),
            series.color,
        );
    }
    for (bar, color) in special {
        canvas.shape(
            area.x,
            area.y,
            area.width,
            area.height,
            Some(format!("F1{bar}")),
            color,
        );
    }
}

/// Where the points of a line lie: on their own axis, or in the middle of `count` categories.
struct LineLayout<'a> {
    positions: Option<&'a Axis>,
    count: usize,
}

fn draw_line(
    canvas: &mut Canvas,
    area: &PlotArea,
    axis: &Axis,
    layout: &LineLayout<'_>,
    kind: Kind,
    series: &Series,
    spans: &[(f64, f64)],
) {
    let band = area.width / layout.count as f64;
    let x_of = |index: usize| match layout.positions {
        Some(axis) => {
            let value = series
                .positions
                .get(index)
                .copied()
                .unwrap_or(index as f64 + 1.0);
            area.width * axis.share(value)
        }
        None => band * (index as f64 + 0.5),
    };
    let y_of = |value: f64| area.height * (1.0 - axis.share(value));
    let points = spans
        .iter()
        .enumerate()
        .filter(|(_, span)| span.0.is_finite() && span.1.is_finite())
        .map(|(index, span)| (index, x_of(index), y_of(span.0), y_of(span.1)))
        .collect::<Vec<_>>();
    if points.is_empty() {
        return;
    }
    if kind == Kind::Scatter {
        let mut path = String::from("F1");
        for (_, x, _, y) in &points {
            let _ = write!(
                path,
                "M{},{}L{},{}L{},{}L{},{}Z",
                round(x - 3.5),
                round(*y),
                round(*x),
                round(y - 3.5),
                round(x + 3.5),
                round(*y),
                round(*x),
                round(y + 3.5)
            );
        }
        canvas.shape(
            area.x,
            area.y,
            area.width,
            area.height,
            Some(path),
            series.color,
        );
        return;
    }
    let mut path = String::from("F1");
    let mut previous = None;
    for (index, x, _, y) in &points {
        let command = if previous.is_some_and(|last: usize| last + 1 == *index) {
            'L'
        } else {
            'M'
        };
        let _ = write!(path, "{command}{},{}", round(*x), round(*y));
        previous = Some(*index);
    }
    if kind == Kind::Area {
        let mut fill = path.replace('M', "L").replacen("F1L", "F1M", 1);
        for (_, x, base, _) in points.iter().rev() {
            let _ = write!(fill, "L{},{}", round(*x), round(*base));
        }
        fill.push('Z');
        canvas.shape(
            area.x,
            area.y,
            area.width,
            area.height,
            Some(fill),
            series.color,
        );
        return;
    }
    canvas.stroke(area, path, series.color, 2.5);
}
